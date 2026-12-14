// Direct .mcdx / .mctx package reader. No Mathcad process or COM needed:
// opens the OOXML zip, reads worksheet.xml / result.xml / settings and the
// WPF FlowDocument XAML packages, and renders math50 XML as readable text.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MathcadMcp;

internal static class Mcdx
{
    private const string WorksheetNs = "http://schemas.mathsoft.com/worksheet50";
    private const string MathNs = "http://schemas.mathsoft.com/math50";
    private const string ResultNs = "http://schemas.mathsoft.com/result10";

    // ------------------------------------------------------------ package access

    private static ZipArchive OpenZip(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("path is required");
        }

        var candidates = new List<string> { path };
        if (path.StartsWith("Z:\\", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add("/" + path.Substring(3).Replace('\\', '/'));
        }
        else if (path.StartsWith('/'))
        {
            candidates.Add("Z:" + path.Replace('/', '\\'));
        }
        else if (path.StartsWith("Z:", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add("/" + path.Substring(2).TrimStart('\\').Replace('\\', '/'));
        }

        Exception? last = null;
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return ZipFile.OpenRead(candidate);
                }
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw new FileNotFoundException(
            "cannot open worksheet package '" + path + "'" +
            (last != null ? " (" + last.Message + ")" : ""));
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string name)
    {
        var normalized = name.Replace('\\', '/').TrimStart('/');
        var exact = zip.GetEntry(normalized);
        if (exact != null)
        {
            return exact;
        }
        foreach (var entry in zip.Entries)
        {
            if (string.Equals(entry.FullName.Replace('\\', '/'), normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }
        return null;
    }

    private static XDocument? LoadEntryXml(ZipArchive zip, string name)
    {
        var entry = FindEntry(zip, name);
        if (entry == null)
        {
            return null;
        }
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static Dictionary<string, string> LoadRelationships(ZipArchive zip, string relsPath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var doc = LoadEntryXml(zip, relsPath);
        if (doc == null)
        {
            return map;
        }
        foreach (var rel in doc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
        {
            var id = rel.Attribute("Id")?.Value;
            var target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
            {
                map[id] = target.TrimStart('/');
            }
        }
        return map;
    }

    // ------------------------------------------------------------ info

    public static JsonObject Info(string path)
    {
        using var zip = OpenZip(path);
        var result = new JsonObject { ["path"] = path };

        var entries = new JsonArray();
        foreach (var entry in zip.Entries)
        {
            entries.Add(new JsonObject
            {
                ["name"] = entry.FullName,
                ["size"] = entry.Length,
                ["compressedSize"] = entry.CompressedLength
            });
        }
        result["entries"] = entries;
        result["entryCount"] = entries.Count;

        // docProps/core.xml
        var core = LoadEntryXml(zip, "docProps/core.xml");
        if (core?.Root != null)
        {
            var coreObj = new JsonObject();
            foreach (var child in core.Root.Elements())
            {
                var key = child.Name.LocalName;
                var value = child.Value.Trim();
                if (value.Length > 0 && !coreObj.ContainsKey(key))
                {
                    coreObj[key] = value;
                }
            }
            var title = coreObj["title"]?.GetValue<string>();
            var creator = coreObj["creator"]?.GetValue<string>();
            result["core"] = coreObj;
            result["title"] = title;
            result["creator"] = creator;
        }

        var app = LoadEntryXml(zip, "docProps/app.xml");
        if (app?.Root != null)
        {
            var appObj = new JsonObject();
            foreach (var child in app.Root.Elements())
            {
                var key = child.Name.LocalName;
                if (child.HasElements)
                {
                    var nested = new JsonObject();
                    foreach (var a in child.Attributes())
                    {
                        nested[a.Name.LocalName] = Scalar(a.Value);
                    }
                    nested["value"] = child.Value.Trim();
                    appObj[key] = nested;
                }
                else
                {
                    var raw = child.Value.Trim();
                    if (raw.Length > 0)
                    {
                        appObj[key] = Scalar(raw);
                    }
                }
            }
            foreach (var a in app.Root.Attributes())
            {
                if (a.Name.LocalName != "noNamespaceSchemaLocation")
                {
                    appObj[a.Name.LocalName] = a.Value;
                }
            }
            result["app"] = appObj;
        }

        // mathcad/settings/calculation.xml
        var calc = LoadEntryXml(zip, "mathcad/settings/calculation.xml");
        if (calc?.Root != null)
        {
            var calcObj = new JsonObject();
            foreach (var a in calc.Root.Attributes())
            {
                if (a.Name.LocalName == "xmlns" || a.Name.NamespaceName == XNamespace.Xmlns)
                {
                    continue;
                }
                calcObj[a.Name.LocalName] = Scalar(a.Value);
            }
            foreach (var child in calc.Root.Elements())
            {
                if (child.HasElements)
                {
                    var nested = new JsonObject();
                    foreach (var a in child.Attributes())
                    {
                        nested[a.Name.LocalName] = Scalar(a.Value);
                    }
                    foreach (var gc in child.Elements())
                    {
                        var gcObj = new JsonObject();
                        foreach (var a in gc.Attributes())
                        {
                            gcObj[a.Name.LocalName] = Scalar(a.Value);
                        }
                        if (!gc.HasElements)
                        {
                            var text = gc.Value.Trim();
                            if (text.Length > 0)
                            {
                                gcObj["value"] = text;
                            }
                        }
                        nested[gc.Name.LocalName] = gcObj;
                    }
                    calcObj[child.Name.LocalName] = nested;
                }
                else
                {
                    var nested = new JsonObject();
                    foreach (var a in child.Attributes())
                    {
                        nested[a.Name.LocalName] = Scalar(a.Value);
                    }
                    var text = child.Value.Trim();
                    if (text.Length > 0)
                    {
                        nested["value"] = text;
                    }
                    calcObj[child.Name.LocalName] = nested;
                }
            }
            result["calculation"] = calcObj;
        }

        // worksheet.xml: region counts + dimensions
        var worksheet = LoadEntryXml(zip, "mathcad/worksheet.xml");
        if (worksheet?.Root != null)
        {
            var regions = worksheet.Descendants().Where(e => e.Name.LocalName == "region").ToList();
            var byType = new JsonObject();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            double maxRight = 0;
            double maxBottom = 0;
            foreach (var region in regions)
            {
                var type = RegionType(region);
                counts[type] = counts.TryGetValue(type, out var c) ? c + 1 : 1;

                double left = ParseDouble(region.Attribute("left")?.Value);
                double top = ParseDouble(region.Attribute("top")?.Value);
                double width = ParseDouble(region.Attribute("actualWidth")?.Value);
                if (width <= 0)
                {
                    width = ParseDouble(region.Attribute("width")?.Value);
                }
                double height = ParseDouble(region.Attribute("actualHeight")?.Value);
                if (height <= 0)
                {
                    height = ParseDouble(region.Attribute("height")?.Value);
                }
                maxRight = Math.Max(maxRight, left + width);
                maxBottom = Math.Max(maxBottom, top + height);
            }
            foreach (var kv in counts.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                byType[kv.Key] = kv.Value;
            }
            result["regions"] = new JsonObject
            {
                ["count"] = regions.Count,
                ["byType"] = byType
            };
            result["dimensions"] = new JsonObject
            {
                ["width"] = maxRight,
                ["height"] = maxBottom
            };
        }

        // result.xml summary
        var results = LoadEntryXml(zip, "mathcad/result.xml");
        if (results?.Root != null)
        {
            var data = results.Descendants().Where(e => e.Name.LocalName == "resultData").ToList();
            int withValue = 0, errors = 0, warnings = 0, traces = 0;
            var statuses = new JsonObject();
            var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var rd in data)
            {
                var status = rd.Attribute("calculation-status")?.Value ?? "";
                if (status.Length > 0)
                {
                    statusCounts[status] = statusCounts.TryGetValue(status, out var sc) ? sc + 1 : 1;
                }
                if (rd.Elements().Any(e => e.Name.LocalName == "result") ||
                    rd.Descendants().Any(e => e.Name.LocalName == "result"))
                {
                    withValue++;
                }
                errors += rd.Descendants().Count(e => e.Name.LocalName == "engineError");
                warnings += rd.Descendants().Count(e => e.Name.LocalName == "Warning");
                if (rd.Descendants().Any(e => e.Name.LocalName == "Trace2dResult"))
                {
                    traces++;
                }
            }
            foreach (var kv in statusCounts)
            {
                statuses[kv.Key] = kv.Value;
            }
            result["results"] = new JsonObject
            {
                ["present"] = true,
                ["count"] = data.Count,
                ["withValue"] = withValue,
                ["errors"] = errors,
                ["warnings"] = warnings,
                ["traces"] = traces,
                ["statuses"] = statuses
            };
        }
        else
        {
            result["results"] = new JsonObject { ["present"] = false, ["count"] = 0 };
        }

        return result;
    }

    // ------------------------------------------------------------ regions

    public static JsonObject Regions(string path)
    {
        using var zip = OpenZip(path);
        var worksheet = LoadEntryXml(zip, "mathcad/worksheet.xml")
                        ?? throw new FileNotFoundException(
                            "mathcad/worksheet.xml not found in package '" + path + "'");
        var rels = LoadRelationships(zip, "mathcad/_rels/worksheet.xml.rels");
        var textCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regions = new JsonArray();

        if (worksheet.Root != null)
        {
            foreach (var region in worksheet.Descendants().Where(e => e.Name.LocalName == "region"))
            {
                regions.Add(RegionToJson(region, zip, rels, textCache));
            }
        }

        return new JsonObject
        {
            ["path"] = path,
            ["count"] = regions.Count,
            ["regions"] = regions
        };
    }

    private static JsonObject RegionToJson(XElement region, ZipArchive zip,
        Dictionary<string, string> rels, Dictionary<string, string> textCache)
    {
        var obj = new JsonObject();
        var regionId = region.Attribute("region-id")?.Value ?? "";
        obj["regionId"] = regionId;

        var parent = region.Ancestors().FirstOrDefault(a => a.Name.LocalName == "region");
        if (parent != null)
        {
            obj["parentRegionId"] = parent.Attribute("region-id")?.Value ?? "";
        }

        var content = ContentChild(region);
        var type = content?.Name.LocalName ?? "unknown";
        obj["type"] = type;

        if (content != null && type == "math")
        {
            var top = content.Elements().FirstOrDefault(e => e.Name.LocalName != "resultFormat");
            if (top != null)
            {
                obj["mathType"] = top.Name.LocalName;
                var label = MathLabel(top);
                if (label.Length > 0)
                {
                    obj["label"] = label;
                }
            }
            var rendered = top != null ? RenderMath(top) : "";
            if (rendered.Length > 0)
            {
                obj["content"] = rendered;
            }
            var sym = content.Descendants().FirstOrDefault(e => e.Name.LocalName == "symResult");
            if (sym != null)
            {
                obj["symbolicResult"] = RenderMath(sym);
            }
        }
        else if (content != null && type == "text")
        {
            var text = ExtractTextRegion(content, zip, rels, textCache);
            if (text.Length > 0)
            {
                obj["content"] = text;
            }
        }
        else if (content != null && type == "plot")
        {
            var plotType = content.Elements().FirstOrDefault()?.Name.LocalName ?? "plot";
            obj["plotType"] = plotType;
            var equations = new List<string>();
            foreach (var equation in content.Descendants().Where(e => e.Name.LocalName == "plotEquation"))
            {
                var parts = equation.Elements()
                    .Where(e => e.Name.LocalName == "math")
                    .Select(m => m.Elements().FirstOrDefault(e => e.Name.LocalName != "resultFormat"))
                    .Where(m => m != null)
                    .Select(m => RenderMath(m!))
                    .ToList();
                if (parts.Count > 0)
                {
                    equations.Add(string.Join(" ; ", parts));
                }
            }
            if (equations.Count > 0)
            {
                obj["equations"] = new JsonArray(equations.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
                obj["content"] = plotType + ": " + string.Join("; ", equations);
            }
            else
            {
                obj["content"] = plotType;
            }
            var tracePoints = content.Descendants()
                .Where(e => e.Name.LocalName == "trace")
                .Select(e => e.Attribute("num-of-points")?.Value)
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();
            if (tracePoints.Count > 0)
            {
                obj["tracePoints"] = new JsonArray(tracePoints.Select(v =>
                    (JsonNode?)Scalar(v!)).ToArray());
            }
        }

        // resultRef attributes (math resultRef, trace resultRef, domain start/end)
        var refs = new List<string>();
        CollectResultRefs(region, refs);
        if (refs.Count > 0)
        {
            obj["resultRefs"] = new JsonArray(refs.Select(r => (JsonNode?)ScalarOrString(r)).ToArray());
        }

        // Optional alias attribute/property, wherever the package stores it.
        var alias = FindAlias(region);
        if (!string.IsNullOrEmpty(alias))
        {
            obj["alias"] = alias;
        }

        // Geometry
        AddGeometry(obj, region);

        var known = type is "math" or "text" or "plot";
        var hasContent = obj.ContainsKey("content") || obj.ContainsKey("equations");
        if (!known || !hasContent || content == null)
        {
            var raw = region.ToString(SaveOptions.DisableFormatting);
            obj["raw"] = Snip(raw, 2000);
        }

        return obj;
    }

    private static void AddGeometry(JsonObject obj, XElement region)
    {
        var geo = new JsonObject();
        foreach (var key in new[] { "left", "top", "width", "height", "actualWidth", "actualHeight" })
        {
            var v = region.Attribute(key)?.Value;
            if (v != null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                geo[key] = d;
            }
        }
        if (geo.Count > 0)
        {
            obj["geometry"] = geo;
        }
    }

    private static void CollectResultRefs(XElement element, List<string> refs)
    {
        foreach (var attr in element.Attributes())
        {
            if (attr.Name.LocalName == "resultRef")
            {
                refs.Add(attr.Value);
            }
        }
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName == "region")
            {
                continue;
            }
            CollectResultRefs(child, refs);
        }
    }

    private static string? FindAlias(XElement region)
    {
        foreach (var element in region.DescendantsAndSelf())
        {
            foreach (var attr in element.Attributes())
            {
                if (attr.Name.LocalName.IndexOf("alias", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    !string.IsNullOrWhiteSpace(attr.Value))
                {
                    return attr.Value;
                }
            }
            if (!element.HasElements &&
                element.Name.LocalName.IndexOf("alias", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var text = element.Value.Trim();
                if (text.Length > 0)
                {
                    return text;
                }
            }
        }
        return null;
    }

    private static XElement? ContentChild(XElement region)
    {
        foreach (var child in region.Elements())
        {
            var n = child.Name.LocalName;
            if (n is "metadata" or "indexes" or "rendering" or "mc14-conversion-loss-annotations" or "regions")
            {
                continue;
            }
            return child;
        }
        return null;
    }

    private static string RegionType(XElement region) =>
        ContentChild(region)?.Name.LocalName ?? "unknown";

    // ------------------------------------------------------------ text regions

    private static string ExtractTextRegion(XElement textElement, ZipArchive zip,
        Dictionary<string, string> rels, Dictionary<string, string> textCache)
    {
        var parts = new List<string>();

        foreach (var element in textElement.DescendantsAndSelf())
        {
            var idref = element.Attribute("item-idref")?.Value;
            if (!string.IsNullOrEmpty(idref) && rels.TryGetValue(idref, out var target))
            {
                var text = ExtractXamlPackageText(zip, target, textCache);
                if (text.Length > 0)
                {
                    parts.Add(text);
                }
            }
            if (element.Name.LocalName == "FlowDocument" && element.HasElements)
            {
                var sb = new StringBuilder();
                AppendXamlText(element, sb);
                var inline = NormalizeText(sb.ToString());
                if (inline.Length > 0)
                {
                    parts.Add(inline);
                }
            }
        }

        return string.Join("\n", parts.Distinct());
    }

    private static string ExtractXamlPackageText(ZipArchive outerZip, string entryName,
        Dictionary<string, string> cache)
    {
        if (cache.TryGetValue(entryName, out var cached))
        {
            return cached;
        }

        string text = "";
        try
        {
            var entry = FindEntry(outerZip, entryName);
            if (entry != null)
            {
                using var stream = entry.Open();
                using var inner = new ZipArchive(stream, ZipArchiveMode.Read);
                var xamlEntry = inner.Entries.FirstOrDefault(e =>
                                    e.FullName.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                                ?? inner.Entries.FirstOrDefault();
                if (xamlEntry != null)
                {
                    using var xstream = xamlEntry.Open();
                    var doc = XDocument.Load(xstream);
                    var sb = new StringBuilder();
                    if (doc.Root != null)
                    {
                        AppendXamlText(doc.Root, sb);
                    }
                    text = NormalizeText(sb.ToString());
                }
            }
        }
        catch
        {
            text = "";
        }

        cache[entryName] = text;
        return text;
    }

    private static void AppendXamlText(XElement? element, StringBuilder sb)
    {
        if (element == null)
        {
            return;
        }
        var local = element.Name.LocalName;
        if (local is "Paragraph" or "Section" or "List" or "ListItem")
        {
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
        }
        else if (local == "LineBreak")
        {
            sb.Append('\n');
        }

        foreach (var node in element.Nodes())
        {
            if (node is XText text)
            {
                sb.Append(text.Value);
            }
            else if (node is XElement child)
            {
                AppendXamlText(child, sb);
            }
        }

        if (local == "Paragraph")
        {
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
        }
    }

    private static string NormalizeText(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>();
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                kept.Add(trimmed);
            }
        }
        return string.Join("\n", kept);
    }

    // ------------------------------------------------------------ math rendering

    private static string MathLabel(XElement top)
    {
        if (top.Name.LocalName is "define" or "globalDefine" or "localDefine")
        {
            var lhs = top.Elements().FirstOrDefault();
            if (lhs == null)
            {
                return "";
            }
            if (lhs.Name.LocalName == "function")
            {
                var head = lhs.Elements().FirstOrDefault();
                return head != null ? RenderMath(head) : "";
            }
            return RenderMath(lhs);
        }
        return "";
    }

    private static string RenderMath(XElement? e)
    {
        if (e == null)
        {
            return "";
        }
        var n = e.Name.LocalName;
        switch (n)
        {
            case "id":
                return RenderId(e);
            case "real":
            case "imag":
                return e.Value.Trim();
            case "str":
                return "\"" + e.Value + "\"";
            case "placeholder":
            case "resultPlaceholder":
                return "?";
            case "define":
            case "localDefine":
                return RenderBinary(e, ":=");
            case "globalDefine":
                return RenderBinary(e, "::=");
            case "function":
                return RenderFunction(e);
            case "apply":
                return RenderApply(e);
            case "eval":
                return RenderEval(e);
            case "symEval":
                return RenderSymEval(e);
            case "symResult":
                return string.Join(" ", e.Elements().Select(RenderMath));
            case "parens":
                return "(" + string.Join(", ", e.Elements().Select(RenderMath)) + ")";
            case "sequence":
                return string.Join(", ", e.Elements().Select(RenderMath));
            case "boundVars":
                return string.Join(", ", e.Elements().Select(RenderMath));
            case "lambda":
            {
                var bv = e.Elements().FirstOrDefault(x => x.Name.LocalName == "boundVars");
                var body = e.Elements().LastOrDefault(x => x.Name.LocalName != "boundVars");
                return "lambda(" + (bv != null ? RenderMath(bv) : "") + "): " +
                       (body != null ? RenderMath(body) : "");
            }
            case "unitOverride":
                return RenderUnitOverride(e);
            case "matrix":
                return RenderMatrix(e);
            case "complex":
            {
                var re = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "real")?.Value.Trim();
                var im = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "imag")?.Value.Trim();
                if (re == null && im == null)
                {
                    return e.Value.Trim();
                }
                return (re ?? "0") + " + " + (im ?? "0") + "i";
            }
            case "command":
                return RenderCommand(e);
            case "degree":
                return e.Elements().Any(x => x.Name.LocalName == "placeholder") ? "" : RenderMath(e.Elements().FirstOrDefault());
            case "range":
            case "stepRange":
                return string.Join("..", e.Elements().Select(RenderMath));
            case "unitedValue":
            {
                var kids = e.Elements().ToList();
                if (kids.Count >= 2)
                {
                    return RenderMath(kids[0]) + " " + RenderMath(kids[1]);
                }
                return e.Value.Trim();
            }
            default:
                if (e.HasElements)
                {
                    var kids = e.Elements().ToList();
                    return string.Join(" ", kids.Select(k => RenderMathWithParens(k, 1)));
                }
                return e.Value.Trim();
        }
    }

    private static string RenderBinary(XElement e, string op)
    {
        var kids = e.Elements().ToList();
        if (kids.Count == 0)
        {
            return "";
        }
        if (kids.Count == 1)
        {
            return RenderMath(kids[0]);
        }
        return RenderMath(kids[0]) + op + RenderMath(kids[1]);
    }

    private static string RenderFunction(XElement e)
    {
        var kids = e.Elements().ToList();
        if (kids.Count == 0)
        {
            return "";
        }
        var name = RenderMath(kids[0]);
        var bound = kids.FirstOrDefault(k => k.Name.LocalName == "boundVars");
        IEnumerable<XElement> args = bound != null ? bound.Elements() : kids.Skip(1);
        return name + "(" + string.Join(", ", args.Select(RenderMath)) + ")";
    }

    private static string RenderEval(XElement e)
    {
        var kids = e.Elements().ToList();
        if (kids.Count == 0)
        {
            return "";
        }
        var expr = RenderMath(kids[0]);
        var unitOverride = kids.FirstOrDefault(k => k.Name.LocalName == "unitOverride");
        var unit = unitOverride != null ? RenderUnitOverride(unitOverride) : "";
        return unit.Length > 0 ? expr + " [" + unit + "]" : expr;
    }

    private static string RenderSymEval(XElement e)
    {
        var kids = e.Elements().ToList();
        if (kids.Count == 0)
        {
            return "";
        }
        var expr = RenderMath(kids[0]);
        var commands = kids.Skip(1)
            .Where(k => k.Name.LocalName == "command")
            .Select(RenderCommand)
            .Where(s => s.Length > 0)
            .ToList();
        return commands.Count > 0 ? expr + " | " + string.Join(" | ", commands) : expr;
    }

    private static string RenderCommand(XElement e)
    {
        if (e.Elements().Any(x => x.Name.LocalName == "placeholder"))
        {
            return "";
        }
        return string.Join(", ", e.Elements().Select(RenderMath));
    }

    private static string RenderUnitOverride(XElement e)
    {
        if (e.Elements().Any(x => x.Name.LocalName == "placeholder"))
        {
            return "";
        }
        return string.Join(" ", e.Elements().Select(RenderMath));
    }

    private static string RenderMatrix(XElement e)
    {
        if (!e.HasElements)
        {
            return "[" + e.Value.Trim() + "]";
        }
        var kids = e.Elements().ToList();
        var rowsAttr = e.Attribute("rows")?.Value ?? e.Attribute("row-count")?.Value;
        var colsAttr = e.Attribute("cols")?.Value ?? e.Attribute("column-count")?.Value;
        if (rowsAttr != null && colsAttr != null &&
            int.TryParse(rowsAttr, out var rows) &&
            int.TryParse(colsAttr, out var cols) &&
            rows * cols == kids.Count)
        {
            var rowStrings = new List<string>();
            for (int r = 0; r < rows; r++)
            {
                rowStrings.Add(string.Join(", ", kids.Skip(r * cols).Take(cols).Select(RenderMath)));
            }
            return "[" + string.Join("; ", rowStrings) + "]";
        }
        return "[" + string.Join(", ", kids.Select(RenderMath)) + "]";
    }

    private static string RenderId(XElement id)
    {
        var sb = new StringBuilder();
        foreach (var node in id.Nodes())
        {
            AppendIdNode(node, sb);
        }
        var s = sb.ToString().Trim();
        return s.Length > 0 ? s : (id.Attribute("labels")?.Value ?? "");
    }

    private static void AppendIdNode(XNode node, StringBuilder sb)
    {
        if (node is XText text)
        {
            sb.Append(text.Value);
            return;
        }
        if (node is not XElement el)
        {
            return;
        }
        var local = el.Name.LocalName;
        if (local is "Subscript" or "Superscript")
        {
            sb.Append(local == "Subscript" ? '_' : '^');
            foreach (var child in el.Nodes())
            {
                AppendIdNode(child, sb);
            }
            return;
        }
        foreach (var child in el.Nodes())
        {
            AppendIdNode(child, sb);
        }
    }

    private static int ElementPrec(XElement e)
    {
        if (e.Name.LocalName != "apply")
        {
            return 5;
        }
        var op = e.Elements().FirstOrDefault()?.Name.LocalName;
        return op switch
        {
            "plus" or "minus" => 1,
            "mult" or "div" => 2,
            "pow" => 3,
            "neg" or "percent" or "factorial" => 4,
            _ => 5
        };
    }

    private static string RenderMathWithParens(XElement e, int minPrec)
    {
        var s = RenderMath(e);
        return ElementPrec(e) < minPrec ? "(" + s + ")" : s;
    }

    private static string RenderApply(XElement e)
    {
        var kids = e.Elements().ToList();
        if (kids.Count == 0)
        {
            return "";
        }
        var opEl = kids[0];
        var op = opEl.Name.LocalName;
        var args = kids.Skip(1).ToList();

        switch (op)
        {
            case "plus":
                return string.Join(" + ", args.Select(a => RenderMathWithParens(a, 1)));
            case "minus":
                if (args.Count == 1)
                {
                    return "-" + RenderMathWithParens(args[0], 4);
                }
                if (args.Count >= 2)
                {
                    var first = RenderMathWithParens(args[0], 1);
                    var rest = string.Join(" - ", args.Skip(1).Select(a => RenderMathWithParens(a, 2)));
                    return first + " - " + rest;
                }
                return "-";
            case "mult":
                return string.Join("*", args.Select(a => RenderMathWithParens(a, 2)));
            case "div":
                if (args.Count >= 2)
                {
                    return RenderMathWithParens(args[0], 2) + "/" + RenderMathWithParens(args[1], 3);
                }
                return args.Count == 1 ? "1/" + RenderMathWithParens(args[0], 3) : "";
            case "pow":
                if (args.Count >= 2)
                {
                    return RenderMathWithParens(args[0], 4) + "^" + RenderMathWithParens(args[1], 4);
                }
                return args.Count == 1 ? RenderMath(args[0]) : "";
            case "neg":
                return "-" + (args.Count > 0 ? RenderMathWithParens(args[0], 4) : "");
            case "equal":
                return RenderInfix(" = ", args);
            case "notEqual":
                return RenderInfix(" != ", args);
            case "greaterThan":
                return RenderInfix(" > ", args);
            case "greaterOrEqual":
                return RenderInfix(" >= ", args);
            case "lessThan":
                return RenderInfix(" < ", args);
            case "lessOrEqual":
                return RenderInfix(" <= ", args);
            case "and":
                return RenderInfix(" and ", args);
            case "or":
                return RenderInfix(" or ", args);
            case "xor":
                return RenderInfix(" xor ", args);
            case "derivative":
            case "partDerivative":
            {
                var lambda = args.FirstOrDefault(a => a.Name.LocalName == "lambda");
                if (lambda != null)
                {
                    var bv = lambda.Elements().FirstOrDefault(x => x.Name.LocalName == "boundVars");
                    var body = lambda.Elements().LastOrDefault(x => x.Name.LocalName != "boundVars");
                    var dv = bv != null ? RenderMath(bv) : "x";
                    var dOp = op == "derivative" ? "d/d" : "partial/partial ";
                    return dOp + dv + "(" + (body != null ? RenderMath(body) : "") + ")";
                }
                return "d/d(" + string.Join(", ", args.Select(RenderMath)) + ")";
            }
            case "sqrt":
                return args.Count > 0 ? "sqrt(" + string.Join(", ", args.Select(RenderMath)) + ")" : "sqrt";
            case "absval":
                return args.Count > 0 ? "|" + RenderMath(args[0]) + "|" : "|.|";
            case "factorial":
                return args.Count > 0 ? RenderMathWithParens(args[0], 4) + "!" : "!";
            case "transpose":
                return args.Count > 0 ? RenderMathWithParens(args[0], 4) + "^T" : "^T";
            case "determinant":
                return "det(" + string.Join(", ", args.Select(RenderMath)) + ")";
            case "indexer":
            case "matrow":
            case "matcol":
            case "vectorSum":
            case "vectorize":
            case "conjugate":
            case "percent":
            case "log":
            case "nthRoot":
            case "polar":
            case "crossProduct":
            case "convolution":
            case "circconvolution":
            case "summation":
            case "product":
            case "integral":
            case "indefIntegral":
            case "limit":
            case "Find":
            case "find":
            case "Minimize":
            case "Maximize":
            case "Minerr":
                return op + "(" + string.Join(", ", args.Select(RenderMath)) + ")";
            default:
                if (op is "id" or "apply" or "parens" or "function")
                {
                    return RenderMath(opEl) + "(" + string.Join(", ", args.Select(RenderMath)) + ")";
                }
                if (args.Count == 0)
                {
                    return op;
                }
                return op + "(" + string.Join(", ", args.Select(RenderMath)) + ")";
        }
    }

    private static string RenderInfix(string op, List<XElement> args) =>
        string.Join(op, args.Select(a => RenderMathWithParens(a, 5)));

    // ------------------------------------------------------------ results

    public static JsonObject Results(string path)
    {
        using var zip = OpenZip(path);
        var result = new JsonObject { ["path"] = path };

        var regionMap = BuildResultRegionMap(zip);
        var embedded = new JsonArray();
        var worksheet = LoadEntryXml(zip, "mathcad/worksheet.xml");
        if (worksheet?.Root != null)
        {
            foreach (var sym in worksheet.Descendants().Where(e => e.Name.LocalName == "symResult"))
            {
                var region = sym.Ancestors().FirstOrDefault(a => a.Name.LocalName == "region");
                embedded.Add(new JsonObject
                {
                    ["regionId"] = region?.Attribute("region-id")?.Value ?? "",
                    ["content"] = RenderMath(sym)
                });
            }
        }
        result["embeddedSymbolicResults"] = embedded;

        var resultsDoc = LoadEntryXml(zip, "mathcad/result.xml");
        if (resultsDoc?.Root == null)
        {
            result["hasResults"] = false;
            result["count"] = 0;
            result["results"] = new JsonArray();
            result["note"] = "mathcad/result.xml is absent from this package; embedded symbolic results (if any) are listed above.";
            return result;
        }

        var list = new JsonArray();
        foreach (var rd in resultsDoc.Root.Elements().Where(e => e.Name.LocalName == "resultData"))
        {
            var obj = new JsonObject();
            var id = rd.Attribute("result-id")?.Value ?? "";
            obj["resultId"] = ScalarOrString(id);
            var status = rd.Attribute("calculation-status")?.Value;
            if (status != null)
            {
                obj["status"] = status;
            }

            var regionIds = regionMap.TryGetValue(id, out var ids) ? ids : new List<string>();
            if (regionIds.Count > 0)
            {
                obj["regions"] = new JsonArray(regionIds.Select(r => (JsonNode?)ScalarOrString(r)).ToArray());
            }

            var warnings = new JsonArray();
            foreach (var warning in rd.Descendants().Where(e => e.Name.LocalName == "Warning"))
            {
                var w = new JsonObject();
                foreach (var a in warning.Attributes())
                {
                    w[a.Name.LocalName] = ScalarOrString(a.Value);
                }
                warnings.Add(w);
            }
            if (warnings.Count > 0)
            {
                obj["warnings"] = warnings;
            }

            var errors = new JsonArray();
            foreach (var err in rd.Descendants().Where(e => e.Name.LocalName == "engineError"))
            {
                var eobj = new JsonObject();
                foreach (var a in err.Attributes())
                {
                    eobj[ToCamel(a.Name.LocalName)] = ScalarOrString(a.Value);
                }
                foreach (var child in err.Elements())
                {
                    var key = child.Name.LocalName switch
                    {
                        "errorCode" => "code",
                        "errorArgument" => "argument",
                        "resource-string" => "message",
                        _ => ToCamel(child.Name.LocalName)
                    };
                    eobj[key] = ScalarOrString(child.Value.Trim());
                }
                errors.Add(eobj);
            }
            if (errors.Count > 0)
            {
                obj["errors"] = errors;
            }

            var valueElement = rd.Descendants().FirstOrDefault(e => e.Name.LocalName == "result");
            if (valueElement != null)
            {
                obj["value"] = ParseResultElement(valueElement);
            }

            var trace = rd.Descendants().FirstOrDefault(e => e.Name.LocalName == "Trace2dResult");
            if (trace != null)
            {
                obj["trace"] = ParseTrace(trace);
            }

            if (!obj.ContainsKey("value") && !obj.ContainsKey("trace") &&
                !obj.ContainsKey("errors") && !obj.ContainsKey("warnings") &&
                rd.Elements().Any())
            {
                obj["raw"] = Snip(rd.ToString(SaveOptions.DisableFormatting), 1500);
            }

            list.Add(obj);
        }

        result["hasResults"] = true;
        result["count"] = list.Count;
        result["results"] = list;
        return result;
    }

    private static Dictionary<string, List<string>> BuildResultRegionMap(ZipArchive zip)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var worksheet = LoadEntryXml(zip, "mathcad/worksheet.xml");
        if (worksheet?.Root == null)
        {
            return map;
        }
        foreach (var region in worksheet.Descendants().Where(e => e.Name.LocalName == "region"))
        {
            var regionId = region.Attribute("region-id")?.Value ?? "";
            var refs = new List<string>();
            CollectResultRefs(region, refs);
            foreach (var r in refs)
            {
                if (!map.TryGetValue(r, out var list))
                {
                    list = new List<string>();
                    map[r] = list;
                }
                if (!list.Contains(regionId))
                {
                    list.Add(regionId);
                }
            }
        }
        return map;
    }

    private static JsonNode? ParseResultElement(XElement resultEl)
    {
        var kids = resultEl.Elements().ToList();
        if (kids.Count == 0)
        {
            var raw = resultEl.Value.Trim();
            return raw.Length > 0 ? JsonValue.Create(raw) : null;
        }
        if (kids.Count == 1)
        {
            return ParseMathValue(kids[0]);
        }
        var arr = new JsonArray();
        foreach (var kid in kids)
        {
            arr.Add(ParseMathValue(kid));
        }
        return arr;
    }

    private static JsonNode? ParseMathValue(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "real":
            case "integer":
                return Scalar(e.Value.Trim());
            case "complex":
            {
                var re = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "real")?.Value.Trim();
                var im = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "imag")?.Value.Trim();
                return new JsonObject
                {
                    ["real"] = re != null ? Scalar(re) : null,
                    ["imag"] = im != null ? Scalar(im) : null
                };
            }
            case "str":
            case "string":
                return JsonValue.Create(e.Value);
            case "matrix":
            {
                var vals = e.Elements().Select(ParseMathValue).ToList();
                var rowsAttr = e.Attribute("rows")?.Value ?? e.Attribute("row-count")?.Value;
                var colsAttr = e.Attribute("cols")?.Value ?? e.Attribute("column-count")?.Value;
                if (rowsAttr != null && colsAttr != null &&
                    int.TryParse(rowsAttr, out var rows) && int.TryParse(colsAttr, out var cols) &&
                    rows * cols == vals.Count)
                {
                    var matrix = new JsonArray();
                    for (int r = 0; r < rows; r++)
                    {
                        var row = new JsonArray();
                        for (int c = 0; c < cols; c++)
                        {
                            row.Add(vals[r * cols + c]);
                        }
                        matrix.Add(row);
                    }
                    return matrix;
                }
                return new JsonArray(vals.ToArray());
            }
            case "result":
                return ParseResultElement(e);
            default:
                if (e.HasElements)
                {
                    var obj = new JsonObject();
                    foreach (var kid in e.Elements())
                    {
                        obj[kid.Name.LocalName] = ParseMathValue(kid);
                    }
                    return obj;
                }
                var text = e.Value.Trim();
                return text.Length > 0 ? JsonValue.Create(text) : null;
        }
    }

    private static JsonObject ParseTrace(XElement trace)
    {
        var obj = new JsonObject();
        var traceType = trace.Attribute("TraceType")?.Value;
        if (traceType != null)
        {
            obj["traceType"] = traceType;
        }
        foreach (var info in trace.Elements())
        {
            var name = info.Name.LocalName;
            if (name is "RangeInfo" or "ResultInfo")
            {
                var infoObj = new JsonObject();
                foreach (var a in info.Attributes())
                {
                    infoObj[a.Name.LocalName] = Scalar(a.Value);
                }
                obj[ToCamel(name)] = infoObj;
            }
        }
        var vectors = new JsonArray();
        foreach (var dv in trace.Descendants().Where(e => e.Name.LocalName == "DataVectors"))
        {
            var vobj = new JsonObject();
            foreach (var a in dv.Attributes())
            {
                vobj[a.Name.LocalName] = ScalarOrString(a.Value);
            }
            var numbers = ParseNumberArray(dv.Value);
            if (numbers.Count > 0)
            {
                vobj["pointCount"] = numbers.Count;
                vobj["first"] = new JsonArray(numbers.Take(3).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
                vobj["last"] = new JsonArray(numbers.Skip(Math.Max(0, numbers.Count - 3))
                    .Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            }
            vectors.Add(vobj);
        }
        if (vectors.Count > 0)
        {
            obj["vectors"] = vectors;
        }
        return obj;
    }

    private static List<double> ParseNumberArray(string text)
    {
        var values = new List<double>();
        var trimmed = text.Trim();
        if (trimmed.StartsWith('['))
        {
            trimmed = trimmed.Substring(1);
        }
        if (trimmed.EndsWith(']'))
        {
            trimmed = trimmed.Substring(0, trimmed.Length - 1);
        }
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                values.Add(d);
            }
        }
        return values;
    }

    // ------------------------------------------------------------ small helpers

    private static double ParseDouble(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private static JsonNode Scalar(string value)
    {
        var v = value.Trim();
        if (bool.TryParse(v, out var b))
        {
            return JsonValue.Create(b)!;
        }
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return JsonValue.Create(l)!;
        }
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
            double.IsFinite(d))
        {
            return JsonValue.Create(d)!;
        }
        return JsonValue.Create(v)!;
    }

    private static JsonNode ScalarOrString(string value)
    {
        var v = value.Trim();
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return JsonValue.Create(l)!;
        }
        return Scalar(value);
    }

    private static string ToCamel(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }
        var parts = name.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
        {
            return char.ToLowerInvariant(name[0]) + name.Substring(1);
        }
        var sb = new StringBuilder();
        for (int i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (i == 0)
            {
                sb.Append(char.ToLowerInvariant(p[0])).Append(p.Substring(1));
            }
            else
            {
                sb.Append(char.ToUpperInvariant(p[0])).Append(p.Substring(1));
            }
        }
        return sb.ToString();
    }

    private static string Snip(string text, int max) =>
        text.Length <= max ? text : text.Substring(0, max) + "…[truncated]";
}
