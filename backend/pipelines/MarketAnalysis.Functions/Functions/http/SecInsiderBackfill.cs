using System.Text.Json;
using System.Net.Http.Headers;
using System.IO.Compression;
using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
namespace MarketAnalysis.Functions.Functions.Http;

public class SecInsiderBackfill
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    [Function("SecInsiderBackfill")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Function, "get", "post")]
        HttpRequestData req,
        CancellationToken cancellationToken)
    {
        var query = System.Web.HttpUtility.ParseQueryString(req.Url.Query);

        var quarterId = query["quarter"]?.Trim().ToUpperInvariant()
            ?? "2024Q1";

        if (!System.Text.RegularExpressions.Regex.IsMatch(
            quarterId, @"\A20[0-9]{2}Q[1-4]\z"))
        {
            var error = req.CreateResponse(HttpStatusCode.BadRequest);

            await error.WriteStringAsync(
                "Invalid quarter. Expected format: 2024Q1.");

            return error;
        }

        var url =
            "https://www.sec.gov/files/structureddata/data/" +
            $"insider-transactions-data-sets/{quarterId.ToLowerInvariant()}_form345.zip";

        var userAgent = Environment.GetEnvironmentVariable("SEC_USER_AGENT");

        if (string.IsNullOrWhiteSpace(userAgent))
        {
            var error = req.CreateResponse(HttpStatusCode.InternalServerError);
            await error.WriteStringAsync("SEC_USER_AGENT is not configured.");
            return error;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        using var download = await Client.SendAsync(request, cancellationToken);
        download.EnsureSuccessStatusCode();

        var bytes = await download.Content.ReadAsByteArrayAsync(cancellationToken);

        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        var submissions = ReadTsv(archive, "SUBMISSION.tsv")
            .ToDictionary(row => row["ACCESSION_NUMBER"]);

        var owners = ReadTsv(archive, "REPORTINGOWNER.tsv")
            .ToLookup(row => row["ACCESSION_NUMBER"]);

        var records = new List<object>();
        var hashes = new HashSet<string>();

        int duplicateHashes = 0;

        foreach (var row in ReadTsv(archive, "NONDERIV_TRANS.tsv"))
        {
            if (row["TRANS_CODE"] != "P" ||
                row["TRANS_ACQUIRED_DISP_CD"] != "A")
                continue;

            var accession = row["ACCESSION_NUMBER"];

            if (!submissions.TryGetValue(accession, out var filing))
                continue;

            var reportingOwners = owners[accession].ToArray();

            if (reportingOwners.Length != 1 ||
                filing["DOCUMENT_TYPE"] != "4")
                continue;

            var owner = reportingOwners[0];
            var symbol = filing["ISSUERTRADINGSYMBOL"].Trim().ToUpperInvariant();

            if (string.IsNullOrEmpty(symbol) ||
                !decimal.TryParse(row["TRANS_PRICEPERSHARE"],
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var price) ||
                !decimal.TryParse(row["TRANS_SHARES"],
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var shares) ||
                price <= 0 || shares <= 0)
                continue;

            if (!DateOnly.TryParseExact(filing["FILING_DATE"],
                    "dd-MMM-yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var filingDate) ||
                !DateOnly.TryParseExact(row["TRANS_DATE"],
                    "dd-MMM-yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var transactionDate) ||
                transactionDate > filingDate)
                continue;

            var hashInput =
                $"sec_edgar|{accession}|{row["NONDERIV_TRANS_SK"]}|{owner["RPTOWNERCIK"]}";

            var sourceHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(hashInput)))
                .ToLowerInvariant();

            if (!hashes.Add(sourceHash))
            {
                duplicateHashes++;
                continue;
            }

            var title = owner["RPTOWNER_TITLE"];

            var ownerType = string.Join(", ",
                owner["RPTOWNER_RELATIONSHIP"]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries |
                                StringSplitOptions.TrimEntries)
                    .Select(role => role switch
                    {
                        "Director" => "director",
                        "Officer" => string.IsNullOrWhiteSpace(title)
                            ? "officer" : $"officer: {title}",
                        "TenPercentOwner" => "10 percent owner",
                        _ => role.ToLowerInvariant()
                    }));

            records.Add(new
            {
                symbol,
                filing_date = filingDate.ToString("yyyy-MM-dd"),
                transaction_date = transactionDate.ToString("yyyy-MM-dd"),
                reporting_cik = owner["RPTOWNERCIK"],
                company_cik = filing["ISSUERCIK"],
                transaction_type = "P-Purchase",
                securities_owned = decimal.TryParse(
                    row["SHRS_OWND_FOLWNG_TRANS"],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var owned) ? owned : (decimal?)null,
                reporting_name = owner["RPTOWNERNAME"],
                type_of_owner = ownerType,
                acquisition_or_disposition = "A",
                direct_or_indirect = row["DIRECT_INDIRECT_OWNERSHIP"],
                form_type = "4",
                securities_transacted = shares,
                price,
                security_name = row["SECURITY_TITLE"],
                url = (string?)null,
                provider = "sec_edgar",
                source_hash = sourceHash,
                raw_payload = new
                {
                    source_quarter = quarterId,
                    submission = filing,
                    reporting_owner = new
                    {
                        RPTOWNERCIK = owner["RPTOWNERCIK"],
                        RPTOWNERNAME = owner["RPTOWNERNAME"],
                        RPTOWNER_RELATIONSHIP = owner["RPTOWNER_RELATIONSHIP"],
                        RPTOWNER_TITLE = title
                    },
                    nonderiv_trans = row
                },
                transaction_code = "P",
                transaction_description = "Open market or private purchase"
            });
        }

       if (req.Method == "POST")
        {
            var supabaseUrl = Environment.GetEnvironmentVariable("SUPABASE_API_URL");

            var key = Environment.GetEnvironmentVariable("SUPABASE_SERVICE_ROLE_KEY")
                ?? Environment.GetEnvironmentVariable("SUPABASE_SECRET_KEY");

            if (string.IsNullOrWhiteSpace(supabaseUrl) ||
                string.IsNullOrWhiteSpace(key))
            {
                var error = req.CreateResponse(HttpStatusCode.InternalServerError);
                await error.WriteStringAsync("Supabase settings are missing.");
                return error;
            }

            var endpoint = supabaseUrl.TrimEnd('/') +
                "/rest/v1/insider_trades_sec_stage?on_conflict=source_hash";

            const int batchSize = 100;

            int totalProcessed = 0;
            int batchesCompleted = 0;

            foreach (var batch in records.Chunk(batchSize))
            {
                using var insertRequest =
                    new HttpRequestMessage(HttpMethod.Post, endpoint);

                insertRequest.Headers.Add("apikey", key);

                if (!key.StartsWith("sb_secret_"))
                    insertRequest.Headers.Authorization =
                        new AuthenticationHeaderValue("Bearer", key);

                insertRequest.Headers.Add("Prefer",
                    "resolution=ignore-duplicates,return=minimal,missing=default");

                insertRequest.Content = new StringContent(
                    JsonSerializer.Serialize(batch),
                    Encoding.UTF8,
                    "application/json");

                using var result = await Client.SendAsync(
                    insertRequest, cancellationToken);

                var body = await result.Content.ReadAsStringAsync(cancellationToken);

                if (!result.IsSuccessStatusCode)
                {
                    var error = req.CreateResponse(result.StatusCode);

                    await error.WriteStringAsync(
                        $"Batch {batchesCompleted + 1} failed. " +
                        $"Previously processed: {totalProcessed}. " +
                        $"Status: {result.StatusCode}. {body}");

                    return error;
                }

                totalProcessed += batch.Length;
                batchesCompleted++;
                await Task.Delay(1000, cancellationToken);
            }

            var insertResponse = req.CreateResponse(HttpStatusCode.OK);

            await insertResponse.WriteStringAsync(
                $"Processed: {totalProcessed}, " +
                $"Batches completed: {batchesCompleted}");

            return insertResponse;
        }

        var response = req.CreateResponse(HttpStatusCode.OK);

        await response.WriteAsJsonAsync(new
        {
            quarter = quarterId,
            eligible_rows = records.Count,
            duplicate_hashes = duplicateHashes,
            preview = records.Take(10)
        });

        return response;


    }


    private static IEnumerable<Dictionary<string, string>> ReadTsv(
    ZipArchive archive, string fileName)
{
    var entry = archive.GetEntry(fileName)
        ?? throw new InvalidDataException($"Missing file: {fileName}");

    using var reader = new StreamReader(entry.Open());

    var headers = reader.ReadLine()!.Split('\t');

    while (reader.ReadLine() is { } line)
    {
        if (string.IsNullOrWhiteSpace(line))
            continue;

        var values = line.Split('\t');

        if (values.Length != headers.Length)
            throw new InvalidDataException(
                $"Invalid row in {fileName}");

        var row = new Dictionary<string, string>();

        for (int i = 0; i < headers.Length; i++)
            row[headers[i]] = values[i];

        yield return row;
    }
}



}