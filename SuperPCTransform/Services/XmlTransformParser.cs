using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SuperPCTransform.Models;

namespace SuperPCTransform.Services;

public static class XmlTransformParser
{
    private const double FeetToMeters = 0.3048;

    public static List<XmlTransformEntry> Parse(string xmlPath)
    {
        string rawXml = File.ReadAllText(xmlPath);
        // Strip XML comments so '--' inside Revit-exported comments (e.g. '<--') does not fail strict XML parsing
        string cleanXml = Regex.Replace(rawXml, "<!--.*?-->", string.Empty, RegexOptions.Singleline);
        var doc = XDocument.Parse(cleanXml);
        var entries = new List<XmlTransformEntry>();

        foreach (var elem in doc.Descendants().Where(e =>
                     e.Name.LocalName.Equals("PointCloud", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("Instance", StringComparison.OrdinalIgnoreCase) ||
                     e.Name.LocalName.Equals("Transform", StringComparison.OrdinalIgnoreCase)))
        {
            string? name = elem.Element("Source")?.Element("FileName")?.Value
                           ?? elem.Attribute("Name")?.Value
                           ?? elem.Element("Name")?.Value;
            if (string.IsNullOrWhiteSpace(name)) continue;

            // Support <Matrix4x4><Row>...</Row></Matrix4x4>, <Matrix>...</Matrix>, or BasisX/Y/Z + Origin
            double[]? matrix = TryParseMatrix4x4Element(elem) ?? TryParseMatrixElement(elem);
            double ox = 0, oy = 0, oz = 0;

            if (matrix == null)
            {
                var origin = ParseVec3(elem.Element("Origin"));
                var bx = ParseVec3(elem.Element("BasisX"), (1, 0, 0));
                var by = ParseVec3(elem.Element("BasisY"), (0, 1, 0));
                var bz = ParseVec3(elem.Element("BasisZ"), (0, 0, 1));

                bool isFeet = !string.Equals(elem.Attribute("Unit")?.Value, "m", StringComparison.OrdinalIgnoreCase);
                double scale = isFeet ? FeetToMeters : 1.0;

                ox = origin.x * scale;
                oy = origin.y * scale;
                oz = origin.z * scale;

                matrix =
                [
                    bx.x, by.x, bz.x, ox,
                    bx.y, by.y, bz.y, oy,
                    bx.z, by.z, bz.z, oz,
                    0,    0,    0,    1
                ];
            }
            else
            {
                ox = matrix[3];
                oy = matrix[7];
                oz = matrix[11];
            }

            entries.Add(new XmlTransformEntry
            {
                Name = name.Trim(),
                OriginX = ox,
                OriginY = oy,
                OriginZ = oz,
                Matrix = matrix
            });
        }

        return entries;
    }

    private static (double x, double y, double z) ParseVec3(XElement? el, (double, double, double) fallback = default)
    {
        if (el == null) return fallback;
        double x = ParseDouble(el.Attribute("X")?.Value ?? el.Element("X")?.Value, fallback.Item1);
        double y = ParseDouble(el.Attribute("Y")?.Value ?? el.Element("Y")?.Value, fallback.Item2);
        double z = ParseDouble(el.Attribute("Z")?.Value ?? el.Element("Z")?.Value, fallback.Item3);
        return (x, y, z);
    }

    private static double[]? TryParseMatrix4x4Element(XElement elem)
    {
        var matEl = elem.Element("Matrix4x4");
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

    private static double ParseDouble(string? s, double fallback)
    {
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }
}
