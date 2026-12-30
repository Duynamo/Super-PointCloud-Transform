using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SuperPCTransform.Models;

namespace SuperPCTransform.Services;

public static class XmlTransformParser
{
    private const double FeetToMeters = 0.3048;

    public static List<XmlTransformEntry> Parse(string xmlPath) => ParseDocument(xmlPath).Entries;

    public static XmlDocumentParseResult ParseDocument(string xmlPath)
    {
        string rawXml = File.ReadAllText(xmlPath);
        // Strip XML comments so '--' inside Revit-exported comments (e.g. '<--') does not fail strict XML parsing
        string cleanXml = Regex.Replace(rawXml, "<!--.*?-->", string.Empty, RegexOptions.Singleline);
        var doc = XDocument.Parse(cleanXml);

        int schemaVersion = 1;
        var root = doc.Root;
        if (root != null && int.TryParse(root.Attribute("schema")?.Value, out int parsedSchema) && parsedSchema >= 2)
        {
            schemaVersion = parsedSchema;
        }

        var projectCoords = ParseProjectCoordinates(root);
        var entries = new List<XmlTransformEntry>();

        foreach (var elem in doc.Descendants().Where(e =>
                     e.Name.LocalName.Equals("PointCloud", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("LinkedFile", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("Instance", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("Transform", StringComparison.OrdinalIgnoreCase)))
        {
            string? name = ResolveEntryName(elem);
            if (string.IsNullOrWhiteSpace(name)) continue;

            string typeName = elem.Element("Source")?.Element("TypeName")?.Value?.Trim() ?? string.Empty;
            string linkedFrom = (elem.Element("Source")?.Element("LinkedFrom")?.Value
                                ?? elem.Element("LinkedFrom")?.Value)?.Trim() ?? string.Empty;

            var kind = elem.Name.LocalName.Equals("LinkedFile", StringComparison.OrdinalIgnoreCase)
                ? EntryKind.LinkedFile
                : EntryKind.PointCloud;

            double[]? internalMatrix = TryParseMatrix4x4Element(elem, "InternalMatrix4x4");
            double[]? sharedMatrix = TryParseMatrix4x4Element(elem, "SharedMatrix4x4");
            double[]? legacyMatrix = TryParseMatrix4x4Element(elem, "Matrix4x4") ?? TryParseMatrixElement(elem);

            if (schemaVersion >= 2)
            {
                internalMatrix ??= legacyMatrix;
            }
            else
            {
                // Legacy v1: <Matrix4x4> / <Matrix> / Origin+BasisX/Y/Z
                if (legacyMatrix == null)
                {
                    var origin = ParseVec3(elem.Element("Origin"));
                    var bx = ParseVec3(elem.Element("BasisX"), (1, 0, 0));
                    var by = ParseVec3(elem.Element("BasisY"), (0, 1, 0));
                    var bz = ParseVec3(elem.Element("BasisZ"), (0, 0, 1));

                    bool isFeet = !string.Equals(elem.Attribute("Unit")?.Value, "m", StringComparison.OrdinalIgnoreCase);
                    double scale = isFeet ? FeetToMeters : 1.0;

                    double lox = origin.x * scale;
                    double loy = origin.y * scale;
                    double loz = origin.z * scale;

                    legacyMatrix =
                    [
                        bx.x, by.x, bz.x, lox,
                        bx.y, by.y, bz.y, loy,
                        bx.z, by.z, bz.z, loz,
                        0,    0,    0,    1
                    ];
                }

                sharedMatrix ??= legacyMatrix;
                internalMatrix ??= legacyMatrix;
            }

            double? removedScale = null;
            if (internalMatrix != null)
            {
                var norm = MatrixMath.NormalizeRevitUnitScale(internalMatrix);
                internalMatrix = norm.Matrix;
                removedScale ??= norm.RemovedScale;
            }
            if (sharedMatrix != null)
            {
                var norm = MatrixMath.NormalizeRevitUnitScale(sharedMatrix);
                sharedMatrix = norm.Matrix;
                removedScale ??= norm.RemovedScale;
            }

            double[] effective = sharedMatrix ?? internalMatrix ?? MatrixMath.Identity();
            double ox = effective[3];
            double oy = effective[7];
            double oz = effective[11];

            entries.Add(new XmlTransformEntry
            {
                Name = name.Trim(),
                TypeName = typeName,
                LinkedFrom = linkedFrom,
                Kind = kind,
                SchemaVersion = schemaVersion,
                OriginX = ox,
                OriginY = oy,
                OriginZ = oz,
                Matrix = effective,
                InternalMatrix = internalMatrix,
                SharedMatrix = sharedMatrix,
                EffectiveMatrix = effective,
                NormalizedFromScale = removedScale
            });
        }

        return new XmlDocumentParseResult
        {
            SchemaVersion = schemaVersion,
            ProjectCoordinates = projectCoords,
            Entries = entries
        };
    }

    private static ProjectCoordinatesInfo ParseProjectCoordinates(XElement? root)
    {
        var info = new ProjectCoordinatesInfo();
        var pcEl = root?.Element("ProjectCoordinates");
        if (pcEl == null) return info;

        info.HasProjectCoordinates = true;
        var pbp = ParseVec3(pcEl.Element("ProjectBasePoint"));
        info.ProjectBasePointX = pbp.x;
        info.ProjectBasePointY = pbp.y;
        info.ProjectBasePointZ = pbp.z;

        var sp = ParseVec3(pcEl.Element("SurveyPoint"));
        info.SurveyPointX = sp.x;
        info.SurveyPointY = sp.y;
        info.SurveyPointZ = sp.z;

        info.TrueNorthAngleDeg = ParseDouble(
            pcEl.Element("TrueNorthAngle")?.Attribute("Deg")?.Value ?? pcEl.Element("TrueNorthAngle")?.Value,
            0.0);

        info.SharedTransform = TryParseMatrix4x4Element(pcEl, "SharedTransform");
        return info;
    }

    private static (double x, double y, double z) ParseVec3(XElement? el, (double, double, double) fallback = default)
    {
        if (el == null) return fallback;
        double x = ParseDouble(el.Attribute("X")?.Value ?? el.Element("X")?.Value, fallback.Item1);
        double y = ParseDouble(el.Attribute("Y")?.Value ?? el.Element("Y")?.Value, fallback.Item2);
        double z = ParseDouble(el.Attribute("Z")?.Value ?? el.Element("Z")?.Value, fallback.Item3);
        return (x, y, z);
    }

    private static double[]? TryParseMatrix4x4Element(XElement elem, string elementName = "Matrix4x4")
    {
        var matEl = elem.Element(elementName);
        if (matEl == null) return null;

        var rows = matEl.Elements("Row").ToList();
        if (rows.Count != 4) return null;

        var m = new double[16];
        for (int r = 0; r < 4; r++)
        {
            var parts = rows[r].Value.Split([',', ' ', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4) return null;
            for (int c = 0; c < 4; c++)
            {
                if (!double.TryParse(parts[c], NumberStyles.Float, CultureInfo.InvariantCulture, out m[r * 4 + c]))
                    return null;
            }
        }
        return m;
    }

    private static double[]? TryParseMatrixElement(XElement elem)
    {
        string? raw = elem.Element("Matrix")?.Value ?? elem.Attribute("Matrix")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Split([',', ' ', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 16) return null;
        var m = new double[16];
        for (int i = 0; i < 16; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out m[i]))
                return null;
        }
        return m;
    }

    private static string? ResolveEntryName(XElement elem)
    {
        static bool IsUsable(string? val) =>
            !string.IsNullOrWhiteSpace(val) &&
            !val.Trim().StartsWith("Autodesk.Revit.DB.", StringComparison.OrdinalIgnoreCase);

        static string? FileNameFromPath(string? path)
        {
            if (!IsUsable(path)) return null;
            try
            {
                string fn = Path.GetFileName(path!.Trim());
                return IsUsable(fn) ? fn : path.Trim();
            }
            catch
            {
                return path!.Trim();
            }
        }

        var source = elem.Element("Source");
        string? fileName = source?.Element("FileName")?.Value;
        if (IsUsable(fileName)) return fileName!.Trim();

        string? typeName = source?.Element("TypeName")?.Value;
        if (IsUsable(typeName)) return typeName!.Trim();

        string? rcsFile = FileNameFromPath(source?.Element("RcsFile")?.Value ?? source?.Element("RcsPath")?.Value);
        if (IsUsable(rcsFile)) return rcsFile;

        string? attrName = elem.Attributes()
            .FirstOrDefault(a => a.Name.LocalName.Equals("Name", StringComparison.OrdinalIgnoreCase))?.Value;
        if (IsUsable(attrName)) return attrName!.Trim();

        string? elemName = elem.Element("Name")?.Value;
        if (IsUsable(elemName)) return elemName!.Trim();

        string? filePath = FileNameFromPath(elem.Element("FilePath")?.Value);
        if (IsUsable(filePath)) return filePath;

        return null;
    }

    private static double ParseDouble(string? s, double fallback)
    {
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }
}
