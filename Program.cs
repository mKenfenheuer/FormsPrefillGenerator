using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CsvHelper;
using CsvHelper.Configuration;

namespace FormsPrefillGenerator;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            return args[0].ToLowerInvariant() switch
            {
                "generate-mapping" => GenerateMappingCommand.Run(args[1..]),
                "generate-urls" => GenerateUrlsCommand.Run(args[1..]),
                "-h" or "--help" or "help" => PrintUsage(),
                _ => Fail($"Unknown command: {args[0]}")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            FormsPrefillGenerator — generate Microsoft Forms prefill URLs from CSV data.

            Usage:
              generate-mapping --config <forms_config.json> --data <input.csv> --out <mapping.csv>
                Emits a mapping template (question_id,title,mapped_column_index).
                mapped_column_index is left blank; fill in 0-based CSV column indexes.

              generate-urls --config <forms_config.json> --data <input.csv> --mapping <mapping.csv> --out <output.csv>
                Reads the mapping and writes input.csv with an added 'prefilled_link' column.
                Validates choice values; warns on invalid rows.
            """);
        return 0;
    }

    internal static int Fail(string msg)
    {
        Console.Error.WriteLine(msg);
        return 1;
    }
}

internal static class GenerateMappingCommand
{
    public static int Run(string[] args)
    {
        var opts = ArgParser.Parse(args, "--config", "--data", "--out");
        var config = FormsConfigLoader.Load(opts["--config"]);
        var headers = CsvReaderHelper.ReadHeaders(opts["--data"]);

        using var writer = new StreamWriter(opts["--out"], false, new UTF8Encoding(true));
        using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture);
        csv.WriteField("question_id");
        csv.WriteField("title");
        csv.WriteField("type");
        csv.WriteField("mapped_column_index");
        csv.NextRecord();

        foreach (var q in config.Questions)
        {
            csv.WriteField(q.Id);
            csv.WriteField(q.Title);
            csv.WriteField(q.Kind.ToString());
            csv.WriteField(string.Empty);
            csv.NextRecord();
        }

        Console.WriteLine($"Wrote mapping template with {config.Questions.Count} question rows -> {opts["--out"]}");
        Console.WriteLine($"Input CSV columns ({headers.Count}):");
        for (var i = 0; i < headers.Count; i++)
        {
            Console.WriteLine($"  [{i}] {headers[i]}");
        }
        return 0;
    }
}

internal static class GenerateUrlsCommand
{
    public static int Run(string[] args)
    {
        var opts = ArgParser.Parse(args, "--config", "--data", "--mapping", "--out");
        var config = FormsConfigLoader.Load(opts["--config"]);
        var mapping = MappingLoader.Load(opts["--mapping"], config);

        using var reader = new StreamReader(opts["--data"], Encoding.UTF8, true);
        using var csvIn = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectDelimiter = true,
        });
        csvIn.Read();
        csvIn.ReadHeader();
        var headers = csvIn.HeaderRecord ?? throw new InvalidOperationException("CSV has no header row.");

        using var writer = new StreamWriter(opts["--out"], false, new UTF8Encoding(true));
        using var csvOut = new CsvWriter(writer, CultureInfo.InvariantCulture);
        foreach (var h in headers) csvOut.WriteField(h);
        csvOut.WriteField("prefilled_link");
        csvOut.NextRecord();

        var rowNum = 1;
        var warnings = 0;
        while (csvIn.Read())
        {
            rowNum++;
            var record = new string[headers.Length];
            for (var i = 0; i < headers.Length; i++) record[i] = csvIn.GetField(i) ?? string.Empty;

            var rowWarnings = new List<string>();
            var url = PrefillUrlBuilder.Build(config, mapping, record, rowWarnings);
            foreach (var w in rowWarnings)
            {
                Console.Error.WriteLine($"[row {rowNum}] {w}");
                warnings++;
            }

            foreach (var cell in record) csvOut.WriteField(cell);
            csvOut.WriteField(url);
            csvOut.NextRecord();
        }

        Console.WriteLine($"Wrote {rowNum - 1} rows -> {opts["--out"]} ({warnings} warning(s))");
        return 0;
    }
}

internal static class ArgParser
{
    public static Dictionary<string, string> Parse(string[] args, params string[] required)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--"))
                throw new ArgumentException($"Unexpected positional argument: {args[i]}");
            if (i + 1 >= args.Length)
                throw new ArgumentException($"Missing value for {args[i]}");
            result[args[i]] = args[i + 1];
            i++;
        }
        foreach (var r in required)
        {
            if (!result.ContainsKey(r))
                throw new ArgumentException($"Missing required option: {r}");
        }
        return result;
    }
}

internal enum QuestionKind { TextField, SingleChoice, MultiChoice }

internal sealed class FormsQuestion
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required QuestionKind Kind { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = Array.Empty<string>();
    public bool AllowOtherAnswer { get; init; }
}

internal sealed class FormsConfig
{
    public required string FormId { get; init; }
    public required List<FormsQuestion> Questions { get; init; }
    public Dictionary<string, FormsQuestion> ById { get; } = new();
}

internal static class FormsConfigLoader
{
    public static FormsConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json);
        var form = doc.RootElement.GetProperty("data").GetProperty("form");

        var formId = TryGetString(form, "id")
                     ?? TryGetString(doc.RootElement.GetProperty("data"), "id")
                     ?? throw new InvalidOperationException("Could not locate form id in config (data.form.id or data.id).");

        var questions = new List<FormsQuestion>();
        if (form.TryGetProperty("questions", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in arr.EnumerateArray())
            {
                var parsed = ParseQuestion(q);
                if (parsed != null) questions.Add(parsed);
            }
        }

        var config = new FormsConfig { FormId = formId, Questions = questions };
        foreach (var q in questions) config.ById[q.Id] = q;
        return config;
    }

    private static FormsQuestion? ParseQuestion(JsonElement q)
    {
        var type = TryGetString(q, "type") ?? string.Empty;
        var id = TryGetString(q, "id") ?? string.Empty;
        var title = TryGetString(q, "title") ?? string.Empty;
        if (string.IsNullOrEmpty(id)) return null;

        var infoStr = TryGetString(q, "questionInfo");
        JsonElement info = default;
        var hasInfo = false;
        if (!string.IsNullOrEmpty(infoStr))
        {
            try
            {
                using var infoDoc = JsonDocument.Parse(infoStr);
                info = infoDoc.RootElement.Clone();
                hasInfo = true;
            }
            catch { /* ignore unparseable questionInfo */ }
        }

        return type switch
        {
            "Question.Choice" => new FormsQuestion
            {
                Id = id,
                Title = title,
                Kind = hasInfo && info.TryGetProperty("ChoiceType", out var ct) && ct.GetInt32() == 2
                    ? QuestionKind.MultiChoice : QuestionKind.SingleChoice,
                Choices = hasInfo && info.TryGetProperty("Choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                    ? choices.EnumerateArray().Select(c => TryGetString(c, "Description") ?? string.Empty).ToList()
                    : new List<string>(),
                AllowOtherAnswer = hasInfo && info.TryGetProperty("AllowOtherAnswer", out var aoa) && aoa.GetBoolean(),
            },
            "Question.TextField" => new FormsQuestion
            {
                Id = id,
                Title = title,
                Kind = QuestionKind.TextField,
            },
            _ => null,
        };
    }

    private static string? TryGetString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

internal sealed class MappingEntry
{
    public required string QuestionId { get; init; }
    public required int ColumnIndex { get; init; }
}

internal static class MappingLoader
{
    public static List<MappingEntry> Load(string path, FormsConfig config)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, true);
        using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectDelimiter = true,
        });
        csv.Read();
        csv.ReadHeader();

        var entries = new List<MappingEntry>();
        var rowNum = 1;
        while (csv.Read())
        {
            rowNum++;
            var qid = csv.GetField("question_id")?.Trim() ?? string.Empty;
            var idxStr = csv.GetField("mapped_column_index")?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(qid) || string.IsNullOrEmpty(idxStr)) continue;
            if (!int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                Console.Error.WriteLine($"[mapping row {rowNum}] invalid mapped_column_index '{idxStr}' — skipped");
                continue;
            }
            if (!config.ById.ContainsKey(qid))
            {
                Console.Error.WriteLine($"[mapping row {rowNum}] question_id '{qid}' not found in config — skipped");
                continue;
            }
            entries.Add(new MappingEntry { QuestionId = qid, ColumnIndex = idx });
        }
        return entries;
    }
}

internal static class PrefillUrlBuilder
{
    private const string BaseUrl = "https://forms.microsoft.com/Pages/ResponsePage.aspx";

    public static string Build(FormsConfig config, List<MappingEntry> mapping, string[] row, List<string> warnings)
    {
        var sb = new StringBuilder();
        sb.Append(BaseUrl).Append("?id=").Append(Uri.EscapeDataString(config.FormId));

        foreach (var entry in mapping)
        {
            var q = config.ById[entry.QuestionId];
            if (entry.ColumnIndex < 0 || entry.ColumnIndex >= row.Length)
            {
                warnings.Add($"question '{q.Title}' ({q.Id}): mapped column index {entry.ColumnIndex} out of range");
                continue;
            }
            var raw = row[entry.ColumnIndex];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var formatted = FormatValue(q, raw, warnings);
            if (formatted == null) continue;

            sb.Append('&').Append(q.Id).Append('=').Append(Uri.EscapeDataString(formatted));
        }
        return sb.ToString();
    }

    private static string? FormatValue(FormsQuestion q, string raw, List<string> warnings)
    {
        switch (q.Kind)
        {
            case QuestionKind.TextField:
                return raw;

            case QuestionKind.SingleChoice:
            {
                var v = raw.Trim();
                if (!q.Choices.Any(c => string.Equals(c, v, StringComparison.Ordinal)))
                {
                    if (!q.AllowOtherAnswer)
                    {
                        warnings.Add($"question '{q.Title}' ({q.Id}): value '{v}' is not a valid choice (valid: {string.Join(" | ", q.Choices)})");
                        return null;
                    }
                }
                return "\"" + v + "\"";
            }

            case QuestionKind.MultiChoice:
            {
                var values = SplitMulti(raw);
                if (values.Count == 0) return null;
                var valid = new List<string>();
                foreach (var v in values)
                {
                    if (q.Choices.Any(c => string.Equals(c, v, StringComparison.Ordinal)) || q.AllowOtherAnswer)
                    {
                        valid.Add(v);
                    }
                    else
                    {
                        warnings.Add($"question '{q.Title}' ({q.Id}): value '{v}' is not a valid choice (valid: {string.Join(" | ", q.Choices)})");
                    }
                }
                if (valid.Count == 0) return null;
                var jsonArr = JsonSerializer.Serialize(valid);
                return "\"" + jsonArr.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            }
        }
        return null;
    }

    private static List<string> SplitMulti(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
        {
            try
            {
                var arr = JsonSerializer.Deserialize<List<string>>(trimmed);
                if (arr != null) return arr.Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            }
            catch { /* fall through */ }
        }
        return raw.Split(new[] { ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }
}

internal static class CsvReaderHelper
{
    public static List<string> ReadHeaders(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8, true);
        using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            DetectDelimiter = true,
        });
        csv.Read();
        csv.ReadHeader();
        return csv.HeaderRecord?.ToList() ?? new List<string>();
    }
}
