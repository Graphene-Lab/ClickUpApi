using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClickUp.OpenApiPrep;

internal static partial class Program
{
    private const int Int32Min = int.MinValue;
    private const int Int32Max = int.MaxValue;

    private static readonly HashSet<string> MillisecondIntegerNames = new(
        [
            "date",
            "date_closed",
            "date_created",
            "date_done",
            "date_updated",
            "duration",
            "due_date",
            "end_of_week",
            "end_date",
            "last_viewed",
            "start_date",
            "start_of_week",
            "time",
            "time_estimate",
            "time_spent",
            "timestamp",
            "updated_at",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KiotaStringFormatsToRemove = new(
        ["richtext", "uri", "url"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> StructuralSchemaKeys = new(
        ["properties", "schema", "items", "allOf", "oneOf", "anyOf", "not"],
        StringComparer.Ordinal);

    private static readonly HashSet<string> OperationNames = new(
        ["get", "put", "post", "delete", "options", "head", "patch", "trace"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 256,
    };

    public static int Main(string[] args)
    {
        try
        {
            var options = ParseArguments(args);
            Prepare(options);
            return 0;
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or IOException
                or JsonException
                or InvalidOperationException)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static Options ParseArguments(string[] args)
    {
        if (args.Length == 1 && args[0] is "-h" or "--help")
        {
            PrintUsage();
            Environment.Exit(0);
        }

        if (args.Length < 2 || args[0].StartsWith('-') || args[1].StartsWith('-'))
        {
            PrintUsage();
            throw new ArgumentException("An input and output path are required.");
        }

        var options = new Options(
            Path.GetFullPath(args[0]),
            Path.GetFullPath(args[1]));

        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--resolve-path-refs":
                    options.ResolvePathReferences = true;
                    break;
                case "--strip-path-prefix":
                    options.StripPathPrefix = ReadOptionValue(args, ref index);
                    break;
                case "--base-url":
                    options.BaseUrl = ReadOptionValue(args, ref index);
                    break;
                case "-h" or "--help":
                    PrintUsage();
                    Environment.Exit(0);
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {args[index]}");
            }
        }

        if (string.IsNullOrWhiteSpace(options.StripPathPrefix)
            != string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            throw new ArgumentException(
                "--strip-path-prefix and --base-url must be supplied together.");
        }

        return options;
    }

    private static string ReadOptionValue(string[] args, ref int index)
    {
        index++;
        if (index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Missing value for {args[index - 1]}.");
        }

        return args[index];
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            "Usage: ClickUp.OpenApiPrep <input.json> <output.json> "
            + "[--resolve-path-refs] [--strip-path-prefix <prefix> --base-url <url>]");
    }

    private static void Prepare(Options options)
    {
        var source = LoadDescription(options.InputPath);
        var prepared = (JsonObject)source.DeepClone();

        var pathReferenceStats = new PathReferenceStats();
        var recursivePathSchemasPromoted = 0;
        if (options.ResolvePathReferences)
        {
            recursivePathSchemasPromoted = PromoteSelfReferentialPathSchemas(prepared);
            prepared = (JsonObject)(InlinePathReferences(
                prepared,
                prepared,
                new HashSet<string>(StringComparer.Ordinal),
                pathReferenceStats)
                ?? throw new InvalidOperationException("OpenAPI preparation returned no document."));
        }

        var getViewSchemasRepaired = RepairV2GetViewResponse(prepared);

        var pathsRebased = 0;
        if (options.StripPathPrefix is not null && options.BaseUrl is not null)
        {
            pathsRebased = RebasePaths(prepared, options.StripPathPrefix, options.BaseUrl);
        }

        var numericStats = new NumericStats();
        prepared = (JsonObject)(NormalizeNumericFormats(prepared, null, numericStats)
            ?? throw new InvalidOperationException("Numeric normalization returned no document."));

        var outputDirectory = Path.GetDirectoryName(options.OutputPath);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        File.WriteAllText(
            options.OutputPath,
            prepared.ToJsonString(OutputJsonOptions) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Console.WriteLine(
            $"Prepared {Path.GetFileName(options.InputPath)}: "
            + $"{GetObject(prepared, "paths")?.Count ?? 0} paths, "
            + $"{CountOperations(prepared)} operations, "
            + $"{numericStats.ContentEncodingConverted} numeric formats converted, "
            + $"{numericStats.ContentEncodingRemoved} invalid numeric encodings removed, "
            + $"{numericStats.Int64Inferred} int64 formats inferred, "
            + $"{numericStats.StringFormatsRemoved} unsupported string formats removed, "
            + $"{getViewSchemasRepaired} Get View unions repaired, "
            + $"{pathsRebased} paths rebased, "
            + $"{recursivePathSchemasPromoted} recursive path schemas promoted, "
            + $"{pathReferenceStats.Inlined} path references inlined, "
            + $"{pathReferenceStats.Unresolved} unresolved, "
            + $"{pathReferenceStats.Cycles} cycles.");

        if (pathReferenceStats.Unresolved != 0 || pathReferenceStats.Cycles != 0)
        {
            throw new InvalidOperationException(
                "OpenAPI preparation left unresolved or cyclic path references.");
        }
    }

    private static JsonObject LoadDescription(string path)
    {
        if (!File.Exists(path))
        {
            throw new IOException($"OpenAPI description does not exist: {path}");
        }

        var text = File.ReadAllText(path, Encoding.UTF8);
        var node = JsonNode.Parse(
            text,
            nodeOptions: null,
            documentOptions: new JsonDocumentOptions { MaxDepth = 256 });

        return node as JsonObject
            ?? throw new JsonException($"{path} does not contain an OpenAPI JSON object.");
    }

    private static string DecodeJsonPointerToken(string token)
    {
        return token.Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal);
    }

    private static bool TryResolveJsonPointer(
        JsonNode root,
        string reference,
        out JsonNode? result)
    {
        result = null;
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return false;
        }

        JsonNode? current = root;
        foreach (var rawToken in reference[2..].Split('/'))
        {
            var token = DecodeJsonPointerToken(rawToken);
            switch (current)
            {
                case JsonObject jsonObject
                    when jsonObject.TryGetPropertyValue(token, out var child):
                    current = child;
                    break;
                case JsonArray jsonArray
                    when int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        && index >= 0
                        && index < jsonArray.Count:
                    current = jsonArray[index];
                    break;
                default:
                    return false;
            }
        }

        result = current;
        return current is not null;
    }

    private static bool ContainsReference(JsonNode? value, string reference)
    {
        return value switch
        {
            JsonObject jsonObject => GetString(jsonObject, "$ref") == reference
                || jsonObject.Any(property => ContainsReference(property.Value, reference)),
            JsonArray jsonArray => jsonArray.Any(item => ContainsReference(item, reference)),
            _ => false,
        };
    }

    private static void CollectPathReferences(JsonNode? value, ISet<string> references)
    {
        switch (value)
        {
            case JsonObject jsonObject:
                var reference = GetString(jsonObject, "$ref");
                if (reference?.StartsWith("#/paths/", StringComparison.Ordinal) == true)
                {
                    references.Add(reference);
                }
                foreach (var property in jsonObject)
                {
                    CollectPathReferences(property.Value, references);
                }
                break;
            case JsonArray jsonArray:
                foreach (var item in jsonArray)
                {
                    CollectPathReferences(item, references);
                }
                break;
        }
    }

    private static void ReplaceReference(JsonNode? value, string oldReference, string newReference)
    {
        switch (value)
        {
            case JsonObject jsonObject:
                if (GetString(jsonObject, "$ref") == oldReference)
                {
                    jsonObject["$ref"] = newReference;
                }
                foreach (var property in jsonObject.ToList())
                {
                    ReplaceReference(property.Value, oldReference, newReference);
                }
                break;
            case JsonArray jsonArray:
                foreach (var item in jsonArray)
                {
                    ReplaceReference(item, oldReference, newReference);
                }
                break;
        }
    }

    private static string ComponentNameForPathSchema(JsonObject target, string reference)
    {
        var title = GetString(target, "title");
        var baseName = string.IsNullOrWhiteSpace(title) ? "RecursivePathSchema" : title;
        var words = NonAlphaNumericRegex()
            .Replace(baseName, " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var safeBase = string.Concat(words.Select(ToTitleWord));
        if (safeBase.Length == 0 || char.IsDigit(safeBase[0]))
        {
            safeBase = "Schema" + safeBase;
        }

        var digest = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(reference)))[..8];
        return $"V2{safeBase}{digest}";
    }

    private static string ToTitleWord(string word)
    {
        if (word.Length == 0)
        {
            return string.Empty;
        }

        return char.ToUpperInvariant(word[0])
            + (word.Length > 1 ? word[1..].ToLowerInvariant() : string.Empty);
    }

    private static int PromoteSelfReferentialPathSchemas(JsonObject root)
    {
        var references = new SortedSet<string>(StringComparer.Ordinal);
        CollectPathReferences(root, references);
        var promoted = 0;

        foreach (var reference in references)
        {
            if (!TryResolveJsonPointer(root, reference, out var targetNode)
                || targetNode is not JsonObject target
                || !ContainsReference(target, reference))
            {
                continue;
            }

            var componentName = ComponentNameForPathSchema(target, reference);
            var componentReference = $"#/components/schemas/{componentName}";
            var componentSchema = (JsonObject)target.DeepClone();
            ReplaceReference(componentSchema, reference, componentReference);

            var components = GetOrCreateObject(root, "components");
            var schemas = GetOrCreateObject(components, "schemas");
            schemas[componentName] = componentSchema;
            ReplaceReference(root, reference, componentReference);
            promoted++;
        }

        return promoted;
    }

    private static JsonObject MergeSchemaVariants(JsonObject left, JsonObject right)
    {
        var merged = (JsonObject)left.DeepClone();

        var leftProperties = GetObject(merged, "properties");
        var rightProperties = GetObject(right, "properties");
        if (leftProperties is not null && rightProperties is not null)
        {
            foreach (var property in rightProperties)
            {
                if (leftProperties.TryGetPropertyValue(property.Key, out var leftProperty)
                    && leftProperty is JsonObject leftPropertyObject
                    && property.Value is JsonObject rightPropertyObject)
                {
                    leftProperties[property.Key] = MergeSchemaVariants(
                        leftPropertyObject,
                        rightPropertyObject);
                }
                else if (!leftProperties.ContainsKey(property.Key))
                {
                    leftProperties[property.Key] = property.Value?.DeepClone();
                }
            }
        }

        var leftEnum = GetArray(merged, "enum");
        var rightEnum = GetArray(right, "enum");
        if (leftEnum is not null && rightEnum is not null)
        {
            foreach (var item in rightEnum)
            {
                if (!leftEnum.Any(existing => JsonNode.DeepEquals(existing, item)))
                {
                    leftEnum.Add(item?.DeepClone());
                }
            }
        }

        var leftRequired = GetArray(merged, "required");
        var rightRequired = GetArray(right, "required");
        if (leftRequired is not null && rightRequired is not null)
        {
            var intersection = new JsonArray();
            foreach (var item in leftRequired)
            {
                if (rightRequired.Any(candidate => JsonNode.DeepEquals(candidate, item)))
                {
                    intersection.Add(item?.DeepClone());
                }
            }
            merged["required"] = intersection;
        }
        else if (merged.ContainsKey("required") && rightRequired is null)
        {
            merged.Remove("required");
        }

        foreach (var property in right)
        {
            if (!merged.ContainsKey(property.Key))
            {
                merged[property.Key] = property.Value?.DeepClone();
            }
        }

        return merged;
    }

    private static int RepairV2GetViewResponse(JsonObject root)
    {
        const string reference =
            "#/paths/~1v2~1view~1{view_id}/get/responses/200/"
            + "content/application~1json/schema";

        if (!TryResolveJsonPointer(root, reference, out var schemaNode)
            || schemaNode is not JsonObject schema
            || GetArray(schema, "oneOf") is not { Count: > 0 } variants
            || variants.Any(variant => variant is not JsonObject))
        {
            return 0;
        }

        var merged = (JsonObject)((JsonObject)variants[0]!).DeepClone();
        foreach (var variant in variants.Skip(1).Cast<JsonObject>())
        {
            merged = MergeSchemaVariants(merged, variant);
        }

        foreach (var property in schema)
        {
            if (property.Key != "oneOf")
            {
                merged[property.Key] = property.Value?.DeepClone();
            }
        }

        schema.Clear();
        foreach (var property in merged)
        {
            schema[property.Key] = property.Value?.DeepClone();
        }
        return 1;
    }

    private static int RebasePaths(JsonObject root, string prefix, string baseUrl)
    {
        if (!prefix.StartsWith('/') || prefix.EndsWith('/'))
        {
            throw new InvalidOperationException(
                "The stripped path prefix must start with / and must not end with /. ");
        }

        var paths = GetObject(root, "paths")
            ?? throw new InvalidOperationException(
                "The OpenAPI description does not contain a paths object.");
        var rebasedPaths = new JsonObject();

        foreach (var path in paths)
        {
            if (path.Key != prefix
                && !path.Key.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Path '{path.Key}' does not start with expected prefix '{prefix}'.");
            }

            var rebasedPath = path.Key[prefix.Length..];
            if (rebasedPath.Length == 0)
            {
                rebasedPath = "/";
            }
            if (rebasedPaths.ContainsKey(rebasedPath))
            {
                throw new InvalidOperationException(
                    $"Rebasing produced duplicate path '{rebasedPath}'.");
            }
            rebasedPaths[rebasedPath] = path.Value?.DeepClone();
        }

        var server = new JsonObject { ["url"] = baseUrl.TrimEnd('/') };
        if (GetArray(root, "servers") is { Count: > 0 } originalServers
            && originalServers[0] is JsonObject firstServer
            && GetString(firstServer, "description") is { } description)
        {
            server["description"] = description;
        }

        root["paths"] = rebasedPaths;
        root["servers"] = new JsonArray(server);
        return rebasedPaths.Count;
    }

    private static JsonNode? InlinePathReferences(
        JsonNode? value,
        JsonObject root,
        ISet<string> referenceStack,
        PathReferenceStats stats)
    {
        if (value is JsonArray jsonArray)
        {
            var result = new JsonArray();
            foreach (var item in jsonArray)
            {
                result.Add(InlinePathReferences(item, root, referenceStack, stats));
            }
            return result;
        }

        if (value is not JsonObject jsonObject)
        {
            return value?.DeepClone();
        }

        var reference = GetString(jsonObject, "$ref");
        if (reference?.StartsWith("#/paths/", StringComparison.Ordinal) == true)
        {
            if (referenceStack.Contains(reference))
            {
                stats.Cycles++;
                Console.WriteLine($"Cyclic path reference: {reference}");
                return jsonObject.DeepClone();
            }

            if (!TryResolveJsonPointer(root, reference, out var targetNode)
                || targetNode is not JsonObject target)
            {
                stats.Unresolved++;
                return CopyObjectWithInlinedChildren(
                    jsonObject,
                    root,
                    referenceStack,
                    stats);
            }

            var targetCopy = (JsonObject)target.DeepClone();
            foreach (var property in jsonObject)
            {
                if (property.Key != "$ref")
                {
                    targetCopy[property.Key] = property.Value?.DeepClone();
                }
            }

            stats.Inlined++;
            referenceStack.Add(reference);
            try
            {
                return InlinePathReferences(targetCopy, root, referenceStack, stats);
            }
            finally
            {
                referenceStack.Remove(reference);
            }
        }

        return CopyObjectWithInlinedChildren(jsonObject, root, referenceStack, stats);
    }

    private static JsonObject CopyObjectWithInlinedChildren(
        JsonObject source,
        JsonObject root,
        ISet<string> referenceStack,
        PathReferenceStats stats)
    {
        var result = new JsonObject();
        foreach (var property in source)
        {
            result[property.Key] = InlinePathReferences(
                property.Value,
                root,
                referenceStack,
                stats);
        }
        return result;
    }

    private static bool ContainsLargeInteger(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject jsonObject:
                return jsonObject.Any(property => ContainsLargeInteger(property.Value));
            case JsonArray jsonArray:
                return jsonArray.Any(ContainsLargeInteger);
            case JsonValue:
                var rawValue = value.ToJsonString();
                return BigInteger.TryParse(
                        rawValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var integer)
                    && (integer < Int32Min || integer > Int32Max);
            default:
                return false;
        }
    }

    private static bool NeedsInt64(JsonObject schema, string? propertyName)
    {
        if (GetString(schema, "format") == "int64"
            || GetString(schema, "contentEncoding") == "int64")
        {
            return true;
        }

        foreach (var key in new[] { "example", "examples", "default", "minimum", "maximum" })
        {
            if (schema.TryGetPropertyValue(key, out var value) && ContainsLargeInteger(value))
            {
                return true;
            }
        }

        var description = GetString(schema, "description");
        if (description is not null
            && (description.Contains("millisecond", StringComparison.OrdinalIgnoreCase)
                || description.Contains("unix epoch", StringComparison.OrdinalIgnoreCase)
                || description.Contains("timestamp", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (propertyName is null)
        {
            return false;
        }

        var normalizedName = propertyName;
        foreach (var suffix in new[] { "_gte", "_lte", "_gt", "_lt" })
        {
            if (normalizedName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                normalizedName = normalizedName[..^suffix.Length];
                break;
            }
        }
        return MillisecondIntegerNames.Contains(normalizedName);
    }

    private static JsonNode? NormalizeNumericFormats(
        JsonNode? value,
        string? propertyName,
        NumericStats stats)
    {
        if (value is JsonArray jsonArray)
        {
            var normalizedArray = new JsonArray();
            foreach (var item in jsonArray)
            {
                normalizedArray.Add(NormalizeNumericFormats(item, propertyName, stats));
            }
            return normalizedArray;
        }

        if (value is not JsonObject jsonObject)
        {
            return value?.DeepClone();
        }

        var result = (JsonObject)jsonObject.DeepClone();
        var schemaTypes = GetSchemaTypes(result);
        var contentEncoding = GetString(result, "contentEncoding");
        var stringFormat = GetString(result, "format");

        if (schemaTypes.Contains("integer")
            && contentEncoding is "int32" or "int64")
        {
            if (!result.ContainsKey("format"))
            {
                result["format"] = contentEncoding;
            }
            result.Remove("contentEncoding");
            stats.ContentEncodingConverted++;
        }
        else if (schemaTypes.Contains("number")
            && contentEncoding is "float" or "double")
        {
            if (!result.ContainsKey("format"))
            {
                result["format"] = contentEncoding;
            }
            result.Remove("contentEncoding");
            stats.ContentEncodingConverted++;
        }
        else if (contentEncoding is "int32" or "int64" or "float" or "double")
        {
            result.Remove("contentEncoding");
            stats.ContentEncodingRemoved++;
        }

        if (schemaTypes.Contains("string")
            && stringFormat is not null
            && KiotaStringFormatsToRemove.Contains(stringFormat))
        {
            result.Remove("format");
            stats.StringFormatsRemoved++;
        }

        if (schemaTypes.Contains("integer") && NeedsInt64(result, propertyName))
        {
            if (GetString(result, "format") != "int64")
            {
                result["format"] = "int64";
                stats.Int64Inferred++;
            }
        }

        var normalized = new JsonObject();
        foreach (var property in result)
        {
            var childPropertyName = StructuralSchemaKeys.Contains(property.Key)
                ? propertyName
                : property.Key;

            if (property.Key == "schema" && GetString(result, "name") is { } parameterName)
            {
                childPropertyName = parameterName;
            }

            if (property.Key == "properties" && property.Value is JsonObject properties)
            {
                var normalizedProperties = new JsonObject();
                foreach (var schemaProperty in properties)
                {
                    normalizedProperties[schemaProperty.Key] = NormalizeNumericFormats(
                        schemaProperty.Value,
                        schemaProperty.Key,
                        stats);
                }
                normalized[property.Key] = normalizedProperties;
            }
            else
            {
                normalized[property.Key] = NormalizeNumericFormats(
                    property.Value,
                    childPropertyName,
                    stats);
            }
        }
        return normalized;
    }

    private static HashSet<string> GetSchemaTypes(JsonObject schema)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!schema.TryGetPropertyValue("type", out var typeNode))
        {
            return result;
        }

        if (typeNode is JsonArray types)
        {
            foreach (var type in types)
            {
                if (TryGetString(type, out var typeName))
                {
                    result.Add(typeName);
                }
            }
        }
        else if (TryGetString(typeNode, out var typeName))
        {
            result.Add(typeName);
        }
        return result;
    }

    private static int CountOperations(JsonObject description)
    {
        var paths = GetObject(description, "paths");
        if (paths is null)
        {
            return 0;
        }

        return paths
            .Select(path => path.Value as JsonObject)
            .Where(path => path is not null)
            .Sum(path => path!.Count(operation => OperationNames.Contains(operation.Key)));
    }

    private static JsonObject? GetObject(JsonObject parent, string propertyName)
    {
        return parent.TryGetPropertyValue(propertyName, out var value)
            ? value as JsonObject
            : null;
    }

    private static JsonArray? GetArray(JsonObject parent, string propertyName)
    {
        return parent.TryGetPropertyValue(propertyName, out var value)
            ? value as JsonArray
            : null;
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName)
    {
        if (parent.TryGetPropertyValue(propertyName, out var existing))
        {
            return existing as JsonObject
                ?? throw new InvalidOperationException(
                    $"OpenAPI property '{propertyName}' is not an object.");
        }

        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
    }

    private static string? GetString(JsonObject parent, string propertyName)
    {
        return parent.TryGetPropertyValue(propertyName, out var value)
            && TryGetString(value, out var result)
            ? result
            : null;
    }

    private static bool TryGetString(JsonNode? value, out string result)
    {
        if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var stringValue))
        {
            result = stringValue;
            return true;
        }

        result = string.Empty;
        return false;
    }

    [GeneratedRegex("[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphaNumericRegex();

    private sealed class Options(string inputPath, string outputPath)
    {
        public string InputPath { get; } = inputPath;
        public string OutputPath { get; } = outputPath;
        public bool ResolvePathReferences { get; set; }
        public string? StripPathPrefix { get; set; }
        public string? BaseUrl { get; set; }
    }

    private sealed class PathReferenceStats
    {
        public int Inlined { get; set; }
        public int Unresolved { get; set; }
        public int Cycles { get; set; }
    }

    private sealed class NumericStats
    {
        public int ContentEncodingConverted { get; set; }
        public int ContentEncodingRemoved { get; set; }
        public int Int64Inferred { get; set; }
        public int StringFormatsRemoved { get; set; }
    }
}
