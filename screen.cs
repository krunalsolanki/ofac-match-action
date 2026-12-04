#:package OfacMatch@2.4.0
#:property PublishAot=false

// OfacMatch GitHub Action: screens the names in a CSV or JSON file against the OFAC SDN list.
// Results are potential matches for a person to review. They are not decisions and not legal advice.
//
// Settings come from environment variables that action.yml sets from the inputs (OFACMATCH_*).
// Exit code 0: screened, and no potential match (or fail-on-match is false).
// Exit code 1: a potential match with fail-on-match true, a row that could not be screened, or the list failed to load.

using System.Globalization;
using System.Text;
using System.Text.Json;
using OfacMatch.Data;
using OfacMatch.Screening;

var workspace = Environment.GetEnvironmentVariable("GITHUB_WORKSPACE") is { Length: > 0 } ws ? ws : Directory.GetCurrentDirectory();
string Setting(string name, string fallback = "") =>
    Environment.GetEnvironmentVariable("OFACMATCH_" + name) is { Length: > 0 } value ? value.Trim() : fallback;
string InWorkspace(string path) => Path.GetFullPath(Path.Combine(workspace, path));

int Fail(string message)
{
    Console.WriteLine("::error title=OfacMatch::" + Escape(message));
    return 1;
}

// ---- Settings ----
var inputPath = Setting("FILE");
if (inputPath.Length == 0)
{
    return Fail("The input 'file' is required: a CSV or JSON file of names to screen.");
}

if (!double.TryParse(Setting("MIN_SCORE", "85"), NumberStyles.Float, CultureInfo.InvariantCulture, out var minScore) || minScore < 0 || minScore > 100)
{
    return Fail($"min-score must be a number from 0 to 100, not '{Setting("MIN_SCORE")}'.");
}

if (!int.TryParse(Setting("MAX_RESULTS", "3"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxResults) || maxResults < 1)
{
    return Fail($"max-results must be a whole number of at least 1, not '{Setting("MAX_RESULTS")}'.");
}

bool? Flag(string name, string fallback) => Setting(name, fallback).ToLowerInvariant() switch
{
    "true" or "yes" or "1" => true,
    "false" or "no" or "0" => false,
    _ => null,
};

if (Flag("FAIL_ON_MATCH", "true") is not bool failOnMatch)
{
    return Fail("fail-on-match must be true or false.");
}

if (Flag("HIDE_NAMES", "false") is not bool hideNames)
{
    return Fail("hide-names must be true or false.");
}

var fullInputPath = InWorkspace(inputPath);
if (!File.Exists(fullInputPath))
{
    return Fail($"File not found: {inputPath}");
}

var displayPath = Path.GetRelativePath(workspace, fullInputPath).Replace('\\', '/');
var reportPath = InWorkspace(Setting("REPORT", "ofacmatch-report.json"));

// ---- Read the rows ----
List<InputRow> rows;
try
{
    rows = fullInputPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        ? InputReader.ReadJson(File.ReadAllText(fullInputPath))
        : InputReader.ReadCsv(File.ReadAllText(fullInputPath));
}
catch (Exception ex) when (ex is FormatException or JsonException)
{
    return Fail($"Could not read {displayPath}: {ex.Message}");
}

if (rows.Count == 0)
{
    return Fail($"{displayPath} has no rows to screen. A CSV file needs a header row with a 'name' column.");
}

// ---- Load the SDN list ----
SanctionsList list;
try
{
    var dataDir = Setting("DATA_DIR");
    if (dataDir.Length > 0)
    {
        list = SanctionsList.LoadFromDirectory(InWorkspace(dataDir));
        Console.WriteLine($"Loaded the SDN list from {dataDir}.");
    }
    else
    {
        Console.WriteLine("Downloading the SDN list from OFAC ...");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        list = await SanctionsList.DownloadAsync(http);
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or TaskCanceledException)
{
    // Never let a list that failed to load look like "no matches".
    return Fail($"Could not load the SDN list: {ex.Message}");
}

Console.WriteLine($"{list.Entries.Count:N0} entries loaded (list fingerprint {list.Fingerprint[..12]}).");

// ---- Screen ----
var screener = new SanctionsScreener(list, new ScreeningOptions { MinScore = minScore, MaxResults = maxResults });
var results = new List<RowResult>();
foreach (var row in rows)
{
    try
    {
        results.Add(new RowResult(row, screener.Screen(row.ToRequest()), null));
    }
    catch (ArgumentException ex)
    {
        results.Add(new RowResult(row, [], ex.Message.Split('\n')[0].Replace($" (Parameter '{ex.ParamName}')", string.Empty)));
    }
}

var flagged = results.Where(r => r.Matches.Count > 0).ToList();
var errors = results.Where(r => r.Error is not null).ToList();

// ---- Log lines and annotations (shown on the run and next to the file) ----
string Who(InputRow row) => hideNames ? $"Row {row.Number}" : $"Row {row.Number} ({row.Name})";
string FileRef(InputRow row) =>
    "file=" + EscapeProperty(displayPath) + (row.Line is int line ? ",line=" + line.ToString(CultureInfo.InvariantCulture) : string.Empty);

foreach (var r in errors)
{
    Console.WriteLine($"::error {FileRef(r.Row)},title=Row not screened::{Escape($"{Who(r.Row)} was not screened: {r.Error}")}");
}

foreach (var r in flagged)
{
    var top = r.Matches[0];
    var what = hideNames
        ? $"score {top.Score:0.0}, SDN entry {top.Entry.Id}"
        : $"score {top.Score:0.0} against \"{top.MatchedName}\" (SDN entry {top.Entry.Id}, {string.Join(", ", top.Entry.Programs)})";
    Console.WriteLine($"::warning {FileRef(r.Row)},title=Potential OFAC match::{Escape($"{Who(r.Row)}: potential match, {what}. A person must review it.")}");
}

// ---- JSON report ----
var report = new
{
    tool = "OfacMatch GitHub Action",
    library = typeof(SanctionsScreener).Assembly.GetName().Version?.ToString(3),
    screenedAt = DateTimeOffset.UtcNow,
    file = displayPath,
    minScore,
    listEntries = list.Entries.Count,
    listFingerprint = list.Fingerprint,
    rows = results.Count,
    rowsWithPotentialMatches = flagged.Count,
    rowsNotScreened = errors.Count,
    note = "Potential matches for a person to review. Not decisions and not legal advice.",
    results = results.Select(r => new
    {
        row = r.Row.Number,
        line = r.Row.Line,
        id = r.Row.Id,
        name = r.Row.Name,
        error = r.Error,
        matches = r.Matches.Select(m => new
        {
            score = Math.Round(m.Score, 1),
            matchedBy = m.MatchedBy.ToString(),
            matchedName = m.MatchedName,
            nameKind = m.NameKind.ToString(),
            entryId = m.Entry.Id,
            entryName = m.Entry.Name,
            entryType = m.Entry.Type.ToString(),
            programs = m.Entry.Programs,
            dateOfBirthConflict = m.DateOfBirthConflict,
            countryConflict = m.CountryConflict,
            identifierMatches = m.IdentifierMatches.Select(i => i.Describe()),
            explanation = m.Explain().TrimEnd().Replace("\r\n", "\n"),
        }),
    }),
};
Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

// ---- Job summary ----
var md = new StringBuilder();
md.AppendLine("## OfacMatch OFAC SDN screening");
md.AppendLine();
md.AppendLine($"Screened **{results.Count}** row(s) from `{displayPath}` against {list.Entries.Count:N0} SDN entries (list fingerprint `{list.Fingerprint[..12]}`) at a minimum score of **{minScore:0.##}**.");
md.AppendLine();
md.AppendLine(flagged.Count == 0
    ? (errors.Count == 0 ? "**No potential matches.**" : "**No potential matches in the rows that were screened.**")
    : $"**{flagged.Count} row(s) with potential matches.** A person must review each one.");
if (errors.Count > 0)
{
    md.AppendLine();
    md.AppendLine($"**{errors.Count} row(s) could not be screened** (see the table).");
}

md.AppendLine();
md.AppendLine("> These are potential matches for a person to review, not decisions and not legal advice. A score says how alike two names are written, not whether two records are the same person.");

if (flagged.Count > 0 || errors.Count > 0)
{
    md.AppendLine();
    md.AppendLine(hideNames
        ? "| Row | Score | SDN entry | Programs | Matched by | Flags |\n|---|---|---|---|---|---|"
        : "| Row | Name | Score | Listed name | SDN entry | Programs | Matched by | Flags |\n|---|---|---|---|---|---|---|---|");
    foreach (var r in results.Where(r => r.Matches.Count > 0 || r.Error is not null))
    {
        var rowLabel = r.Row.Id is { Length: > 0 } id ? $"{r.Row.Number} ({Cell(id)})" : r.Row.Number.ToString(CultureInfo.InvariantCulture);
        if (r.Error is not null)
        {
            md.AppendLine(hideNames
                ? $"| {rowLabel} | not screened | | | | {Cell(r.Error)} |"
                : $"| {rowLabel} | {Cell(r.Row.Name)} | not screened | | | | | {Cell(r.Error)} |");
            continue;
        }

        foreach (var m in r.Matches)
        {
            var flags = new List<string>();
            if (m.DateOfBirthConflict) flags.Add("date of birth differs");
            if (m.CountryConflict) flags.Add("country differs");
            var common = $"{m.Score:0.0} | {m.Entry.Id} | {Cell(string.Join(", ", m.Entry.Programs))} | {m.MatchedBy} | {Cell(string.Join("; ", flags))}";
            md.AppendLine(hideNames
                ? $"| {rowLabel} | {common} |"
                : $"| {rowLabel} | {Cell(r.Row.Name)} | {m.Score:0.0} | {Cell(m.MatchedName)} | {m.Entry.Id} | {Cell(string.Join(", ", m.Entry.Programs))} | {m.MatchedBy} | {Cell(string.Join("; ", flags))} |");
        }
    }

    if (!hideNames && flagged.Count > 0)
    {
        md.AppendLine();
        md.AppendLine("### Why each potential match scored as it did");
        foreach (var r in flagged)
        {
            md.AppendLine();
            md.AppendLine($"<details><summary>Row {r.Row.Number}: {Html(r.Row.Name)}</summary>");
            md.AppendLine();
            md.AppendLine("<pre>");
            foreach (var m in r.Matches)
            {
                md.AppendLine(Html(m.Explain().TrimEnd()));
                md.AppendLine();
            }

            md.AppendLine("</pre>");
            md.AppendLine("</details>");
        }
    }
}

md.AppendLine();
md.AppendLine($"Full results: `{Path.GetRelativePath(workspace, reportPath).Replace('\\', '/')}`. Screened with [OfacMatch](https://github.com/krunalsolanki/ofac-match) {report.library}.");

if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryFile)
{
    File.AppendAllText(summaryFile, md.ToString());
}
else
{
    Console.WriteLine(md.ToString());
}

if (Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } outputFile)
{
    File.AppendAllText(outputFile,
        $"rows={results.Count}\nmatches={flagged.Count}\nreport={reportPath}\nlist-fingerprint={list.Fingerprint}\n");
}

Console.WriteLine($"Screened {results.Count} row(s): {flagged.Count} with potential matches, {errors.Count} not screened. Report: {reportPath}");

if (errors.Count > 0)
{
    return Fail($"{errors.Count} row(s) could not be screened. Fix them so that no row is skipped silently.");
}

if (flagged.Count > 0 && failOnMatch)
{
    return Fail($"{flagged.Count} row(s) have potential OFAC SDN matches at score {minScore:0.##} or higher. A person must review them; see the job summary.");
}

return 0;

// ---- Helpers ----
static string Escape(string s) => s.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
static string EscapeProperty(string s) => Escape(s).Replace(":", "%3A").Replace(",", "%2C");
static string Html(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
static string Cell(string s) => Html(s).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ").Replace("`", "\\`").Replace("*", "\\*").Replace("_", "\\_").Replace("[", "\\[");

sealed record RowResult(InputRow Row, IReadOnlyList<ScreeningMatch> Matches, string? Error);

sealed class InputRow
{
    public int Number { get; init; }
    public int? Line { get; init; }
    public string Name { get; init; } = "";
    public string? Id { get; init; }
    public Dictionary<string, string> Fields { get; init; } = new();

    // Column names are matched without case, spaces, dashes or underscores: "Year of birth" = "year_of_birth".
    string? Get(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (Fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    public ScreeningRequest ToRequest()
    {
        var request = new ScreeningRequest(Name);

        var type = Get("type", "entitytype", "partytype");
        if (type is not null)
        {
            request.Type = type.ToLowerInvariant() switch
            {
                "individual" or "person" or "i" => EntryType.Individual,
                "entity" or "company" or "organization" or "organisation" or "business" or "e" => EntryType.Entity,
                "vessel" or "ship" => EntryType.Vessel,
                "aircraft" => EntryType.Aircraft,
                _ => throw new ArgumentException($"Unknown type \"{type}\". Use individual, entity, vessel or aircraft."),
            };
        }

        var year = Get("yearofbirth", "yob", "birthyear", "dateofbirth", "dob", "birthdate");
        if (year is not null)
        {
            // Take the 4-digit year from "1970", "1970-05-01", "01/05/1970" or "1 May 1970".
            var match = System.Text.RegularExpressions.Regex.Match(year, @"(?<!\d)(1[89]\d\d|20\d\d)(?!\d)");
            if (!match.Success)
            {
                throw new ArgumentException($"No 4-digit year of birth found in \"{year}\".");
            }

            request.YearOfBirth = int.Parse(match.Value, CultureInfo.InvariantCulture);
        }

        request.Country = Get("country", "nationality", "countrycode");
        request.Email = Get("email", "emailaddress");
        request.Phone = Get("phone", "phonenumber", "telephone");
        request.Website = Get("website", "url", "web", "domain");
        request.CryptoAddress = Get("cryptoaddress", "crypto", "wallet", "walletaddress");
        request.IdNumber = Get("idnumber", "id_number", "passport", "passportnumber", "nationalid", "taxid", "registrationnumber", "imo", "imonumber", "swift", "bic");
        return request;
    }
}

static class InputReader
{
    static readonly string[] NameKeys = ["name", "fullname", "partyname", "customername"];
    static readonly string[] IdKeys = ["id", "ref", "reference", "caseid", "customerid", "recordid"];

    static string Key(string header) =>
        new string(header.Trim().TrimStart('\uFEFF').ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    static InputRow MakeRow(int number, int? line, Dictionary<string, string> fields)
    {
        var name = NameKeys.Select(k => fields.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (name is null)
        {
            // "First name" and "Last name" columns instead of one name column.
            var first = new[] { "firstname", "givenname", "forename" }.Select(k => fields.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            var last = new[] { "lastname", "surname", "familyname" }.Select(k => fields.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            name = $"{first?.Trim()} {last?.Trim()}".Trim();
        }

        var id = IdKeys.Select(k => fields.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return new InputRow { Number = number, Line = line, Name = name.Trim(), Id = id?.Trim(), Fields = fields };
    }

    public static List<InputRow> ReadCsv(string text)
    {
        var records = ParseCsv(text);
        if (records.Count == 0)
        {
            return [];
        }

        var headers = records[0].Fields.Select(Key).ToArray();
        if (!headers.Any(h => NameKeys.Contains(h) || h is "firstname" or "lastname" or "surname" or "givenname"))
        {
            throw new FormatException("The first row must be a header with a 'name' column (or 'first name' and 'last name').");
        }

        var rows = new List<InputRow>();
        foreach (var (line, fields) in records.Skip(1))
        {
            if (fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var map = new Dictionary<string, string>();
            for (var i = 0; i < headers.Length && i < fields.Count; i++)
            {
                map.TryAdd(headers[i], fields[i]);
            }

            rows.Add(MakeRow(rows.Count + 1, line, map));
        }

        return rows;
    }

    public static List<InputRow> ReadJson(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var array = doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => doc.RootElement,
            JsonValueKind.Object when doc.RootElement.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array => names,
            _ => throw new FormatException("Expected a JSON array of names or objects, or an object with a \"names\" array."),
        };

        var rows = new List<InputRow>();
        foreach (var item in array.EnumerateArray())
        {
            var map = new Dictionary<string, string>();
            if (item.ValueKind == JsonValueKind.String)
            {
                map["name"] = item.GetString()!;
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in item.EnumerateObject())
                {
                    if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    {
                        map.TryAdd(Key(property.Name), property.Value.ToString());
                    }
                }
            }
            else
            {
                throw new FormatException($"Item {rows.Count + 1} is not a name or an object.");
            }

            rows.Add(MakeRow(rows.Count + 1, null, map));
        }

        return rows;
    }

    // RFC 4180 CSV: quoted fields may hold commas, quotes ("") and line breaks. Returns each record with its first line number.
    static List<(int Line, List<string> Fields)> ParseCsv(string text)
    {
        var records = new List<(int, List<string>)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false, any = false;
        int line = 1, recordLine = 1;

        void EndRecord()
        {
            fields.Add(field.ToString());
            field.Clear();
            records.Add((recordLine, fields));
            fields = new List<string>();
            any = false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') { inQuotes = false; }
                else { if (c == '\n') line++; field.Append(c); }
                continue;
            }

            switch (c)
            {
                case '"': inQuotes = true; any = true; break;
                case ',': fields.Add(field.ToString()); field.Clear(); any = true; break;
                case '\r': break;
                case '\n':
                    EndRecord();
                    line++;
                    recordLine = line;
                    break;
                default: field.Append(c); any = true; break;
            }
        }

        if (inQuotes)
        {
            throw new FormatException("A quoted field is not closed.");
        }

        if (any || field.Length > 0)
        {
            EndRecord();
        }

        return records;
    }
}
