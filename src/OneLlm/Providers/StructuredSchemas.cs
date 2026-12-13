using System.Text;
using System.Text.Json.Nodes;

namespace OneLlm.Providers;

/// <summary>
/// What each provider's structured-output mode accepts of a caller's JSON Schema, checked before the request is sent so that a schema the
/// provider would answer with a 400 is downgraded with a warning instead. The caller's schema is never rewritten: it is either sent as given,
/// or (where the provider has no looser mode) given to the model as text.
/// </summary>
internal static class StructuredSchemas
{
    /// <summary>The most findings named in one warning; the rest are counted.</summary>
    private const int MaxNamed = 5;

    /// <summary>The warning code for a schema that is sent without the provider's enforcement.</summary>
    public const string NotEnforcedCode = "structured_output_not_enforced";

    /// <summary>The warning code for a schema that is carried in the prompt because the provider has no native mode for it.</summary>
    public const string FallbackCode = "structured_output_fallback";

    /// <summary>
    /// Why OpenAI's strict mode would refuse the schema (Structured Outputs guide, "Supported schemas"): the root must be an object, every
    /// object must set <c>additionalProperties: false</c> and list all its properties in <c>required</c>, and some keywords are not supported.
    /// </summary>
    public static List<string> OpenAIStrictProblems(JsonObject schema)
    {
        var found = new List<string>();
        if (!IsObjectSchema(schema) || schema["anyOf"] is not null)
        {
            found.Add("the root must be an object (not a union)");
        }

        Walk(schema, "", (node, path) =>
        {
            if (IsObjectSchema(node))
            {
                if (node["additionalProperties"] is not JsonValue ap || !ap.TryGetValue(out bool allowed) || allowed)
                {
                    found.Add($"{Show(path)}: additionalProperties must be false");
                }

                if (node["properties"] is JsonObject props)
                {
                    var required = new HashSet<string>(StringComparer.Ordinal);
                    if (node["required"] is JsonArray list)
                    {
                        foreach (JsonNode? item in list)
                        {
                            if (item is JsonValue v && v.TryGetValue(out string? name) && name is not null)
                            {
                                required.Add(name);
                            }
                        }
                    }

                    List<string> missing = [.. props.Select(static p => p.Key).Where(k => !required.Contains(k))];
                    if (missing.Count > 0)
                    {
                        found.Add($"{Show(path)}: {string.Join(", ", missing)} not listed in required");
                    }
                }
            }

            foreach (string keyword in OpenAIUnsupported)
            {
                if (node.ContainsKey(keyword))
                {
                    found.Add($"{Show(path)}: '{keyword}' is not supported");
                }
            }
        });
        return found;
    }

    private static readonly string[] OpenAIUnsupported = ["allOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas"];

    /// <summary>
    /// Why Anthropic's <c>output_config.format</c> would answer 400 (Structured outputs guide, "JSON Schema limitations" and "Schema complexity
    /// limits"). Anthropic has one enforced mode, so there is no looser setting to fall back to.
    /// </summary>
    public static List<string> AnthropicProblems(JsonObject schema)
    {
        var found = new List<string>();
        int optional = 0;
        int unions = 0;
        JsonObject? defs = schema["$defs"] as JsonObject ?? schema["definitions"] as JsonObject;
        Walk(schema, "", (node, path) =>
        {
            if (IsObjectSchema(node))
            {
                if (node["additionalProperties"] is not JsonValue ap || !ap.TryGetValue(out bool allowed) || allowed)
                {
                    found.Add($"{Show(path)}: additionalProperties must be false");
                }

                if (node["properties"] is JsonObject props)
                {
                    var required = new HashSet<string>(StringComparer.Ordinal);
                    if (node["required"] is JsonArray list)
                    {
                        foreach (JsonNode? item in list)
                        {
                            if (item is JsonValue v && v.TryGetValue(out string? name) && name is not null)
                            {
                                required.Add(name);
                            }
                        }
                    }

                    optional += props.Count(p => !required.Contains(p.Key));
                }
            }

            foreach (string keyword in AnthropicUnsupported)
            {
                if (node.ContainsKey(keyword))
                {
                    found.Add($"{Show(path)}: '{keyword}' is not supported");
                }
            }

            if (node["minItems"] is JsonValue mi && mi.TryGetValue(out long min) && min > 1)
            {
                found.Add($"{Show(path)}: minItems above 1 is not supported");
            }

            if (node["format"] is JsonValue f && f.TryGetValue(out string? format) && format is not null && !AnthropicFormats.Contains(format))
            {
                found.Add($"{Show(path)}: format '{format}' is not supported");
            }

            if (node["anyOf"] is not null || node["type"] is JsonArray)
            {
                unions++;
            }

            if (node["allOf"] is JsonArray all && all.Any(static a => a is JsonObject o && o.ContainsKey("$ref")))
            {
                found.Add($"{Show(path)}: allOf with $ref is not supported");
            }

            if (node["$ref"] is JsonValue r && r.TryGetValue(out string? target) && target is not null && !target.StartsWith('#'))
            {
                found.Add($"{Show(path)}: an external $ref is not supported");
            }

            if (node["enum"] is JsonArray values && values.Any(static e => e is JsonObject or JsonArray))
            {
                found.Add($"{Show(path)}: enum values must be strings, numbers, booleans or null");
            }
        });

        if (HasRecursion(schema, defs))
        {
            found.Add("recursive schemas are not supported");
        }

        if (optional > 24)
        {
            found.Add($"{optional} optional properties exceed the limit of 24 (list them in required)");
        }

        if (unions > 16)
        {
            found.Add($"{unions} union types (anyOf or type lists) exceed the limit of 16");
        }

        return found;
    }

    private static readonly string[] AnthropicUnsupported =
        ["minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength", "maxItems"];

    private static readonly HashSet<string> AnthropicFormats = new(StringComparer.Ordinal)
    {
        "date-time", "time", "date", "duration", "email", "hostname", "uri", "ipv4", "ipv6", "uuid",
    };

    /// <summary>
    /// Keywords Gemini accepts in a schema but does not enforce while decoding (Structured outputs page, "Limitations"); the service ignores them
    /// and the caller has to check the answer.
    /// </summary>
    public static List<string> GeminiUnenforced(JsonObject schema)
    {
        var found = new List<string>();
        Walk(schema, "", (node, path) =>
        {
            foreach (string keyword in GeminiIgnored)
            {
                if (node.ContainsKey(keyword))
                {
                    found.Add($"{Show(path)}: '{keyword}'");
                }
            }
        });
        return found;
    }

    private static readonly string[] GeminiIgnored =
        ["minLength", "maxLength", "minProperties", "maxProperties", "uniqueItems", "contains", "minContains", "maxContains"];

    /// <summary>
    /// Keywords the older <c>responseSchema</c> form (an OpenAPI subset) has no place for; they are left out of what is sent.
    /// </summary>
    public static List<string> GeminiSubsetDropped(JsonObject schema)
    {
        var found = new List<string>();
        Walk(schema, "", (node, path) =>
        {
            foreach (KeyValuePair<string, JsonNode?> p in node)
            {
                if (!GeminiSubsetKnown.Contains(p.Key) && !AnnotationOnly.Contains(p.Key))
                {
                    found.Add($"{Show(path)}: '{p.Key}'");
                }
            }
        });
        return found;
    }

    private static readonly HashSet<string> GeminiSubsetKnown = new(StringComparer.Ordinal)
    {
        "type", "nullable", "format", "title", "description", "enum", "required", "minItems", "maxItems", "minProperties", "maxProperties",
        "minimum", "maximum", "minLength", "maxLength", "pattern", "example", "default", "const", "items", "properties", "anyOf", "oneOf",
        "$ref", "$defs", "definitions",
    };

    private static readonly HashSet<string> AnnotationOnly = new(StringComparer.Ordinal) { "$schema", "$id", "$comment", "examples", "deprecated", "readOnly", "writeOnly" };

    /// <summary>
    /// The instruction that carries a schema in the system prompt, for providers or models without a native schema mode. It names the schema
    /// and asks for the JSON alone; the text contains the word JSON, which OpenAI's JSON mode requires somewhere in the conversation.
    /// </summary>
    public static string PromptInstruction(ResponseFormat format) =>
        "Answer with a single JSON value that conforms to the JSON Schema below. Output only the JSON, so that your whole reply parses as JSON as it is: no prose before or after it and no code fences (do not start with ```).\n"
        + $"Schema name: {format.SchemaName}\n{format.Schema!.ToJsonString()}";

    /// <summary>The request with the schema moved into the system prompt, asking for plain text or JSON mode as <paramref name="newFormat"/> says.</summary>
    public static ChatRequest WithSchemaInPrompt(ChatRequest request, ResponseFormat format, ResponseFormat? newFormat)
    {
        string instruction = PromptInstruction(format);
        string system = string.IsNullOrEmpty(request.System) ? instruction : request.System + "\n\n" + instruction;
        return request with { System = system, ResponseFormat = newFormat };
    }

    /// <summary>Joins findings into a sentence tail: the first few named, the rest counted.</summary>
    public static string Summarize(List<string> found)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < found.Count && i < MaxNamed; i++)
        {
            sb.Append(i == 0 ? "" : "; ").Append(found[i]);
        }

        if (found.Count > MaxNamed)
        {
            sb.Append("; and ").Append((found.Count - MaxNamed).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(" more");
        }

        return sb.ToString();
    }

    private static bool IsObjectSchema(JsonObject node) =>
        node["properties"] is not null
        || (node["type"] is JsonValue t && t.TryGetValue(out string? type) && type == "object")
        || (node["type"] is JsonArray list && list.Any(static i => i is JsonValue v && v.TryGetValue(out string? s) && s == "object"));

    private static string Show(string path) => path.Length == 0 ? "/" : path;

    // Visits every subschema: the places JSON Schema puts schemas, never the values of enum, const, default or examples.
    private static void Walk(JsonObject node, string path, Action<JsonObject, string> visit, int depth = 0)
    {
        if (depth > 64)
        {
            return;
        }

        visit(node, path);
        foreach (string key in SchemaMaps)
        {
            if (node[key] is JsonObject map)
            {
                foreach (KeyValuePair<string, JsonNode?> p in map)
                {
                    if (p.Value is JsonObject child)
                    {
                        Walk(child, $"{path}/{key}/{p.Key}", visit, depth + 1);
                    }
                }
            }
        }

        foreach (string key in SchemaLists)
        {
            if (node[key] is JsonArray list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] is JsonObject child)
                    {
                        Walk(child, $"{path}/{key}/{i}", visit, depth + 1);
                    }
                }
            }
        }

        foreach (string key in SchemaSingles)
        {
            if (node[key] is JsonObject child)
            {
                Walk(child, $"{path}/{key}", visit, depth + 1);
            }
        }
    }

    private static readonly string[] SchemaMaps = ["properties", "$defs", "definitions", "patternProperties", "dependentSchemas"];

    private static readonly string[] SchemaLists = ["anyOf", "oneOf", "allOf", "prefixItems"];

    private static readonly string[] SchemaSingles = ["items", "additionalProperties", "not", "if", "then", "else", "contains"];

    // A reference cycle through $defs: following $ref from the root comes back to a definition already on the path.
    private static bool HasRecursion(JsonObject root, JsonObject? defs)
    {
        if (defs is null)
        {
            return false;
        }

        var onPath = new HashSet<string>(StringComparer.Ordinal);
        bool cycle = false;

        void Visit(JsonObject node, int depth)
        {
            if (cycle || depth > 64)
            {
                return;
            }

            if (node["$ref"] is JsonValue r && r.TryGetValue(out string? target) && target is not null && target.StartsWith('#'))
            {
                string name = target[(target.LastIndexOf('/') + 1)..];
                if (target == "#")
                {
                    cycle = true;
                    return;
                }

                if (defs[name] is JsonObject def)
                {
                    if (!onPath.Add(name))
                    {
                        cycle = true;
                        return;
                    }

                    Visit(def, depth + 1);
                    onPath.Remove(name);
                }
            }

            foreach (string key in SchemaMaps)
            {
                if (key is "$defs" or "definitions")
                {
                    continue;
                }

                if (node[key] is JsonObject map)
                {
                    foreach (KeyValuePair<string, JsonNode?> p in map)
                    {
                        if (p.Value is JsonObject c)
                        {
                            Visit(c, depth + 1);
                        }
                    }
                }
            }

            foreach (string key in SchemaLists)
            {
                if (node[key] is JsonArray list)
                {
                    foreach (JsonNode? item in list)
                    {
                        if (item is JsonObject c)
                        {
                            Visit(c, depth + 1);
                        }
                    }
                }
            }

            foreach (string key in SchemaSingles)
            {
                if (node[key] is JsonObject c)
                {
                    Visit(c, depth + 1);
                }
            }
        }

        Visit(root, 0);
        return cycle;
    }
}
