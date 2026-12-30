using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SuperPCTransform.Models;

public enum EntryKind
{
    PointCloud,
    LinkedFile
}

public enum VizOriginMode
{
    InternalOrigin,
    ProjectBasePoint,
    CustomPoint
}

public static class MatrixMath
{
    public static double[] Identity() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    public static double[] Translation(double x, double y, double z) =>
    [
        1, 0, 0, x,
        0, 1, 0, y,
        0, 0, 1, z,
        0, 0, 0, 1
    ];

    public static double[] Multiply(double[] a, double[] b)
    {
        var r = new double[16];
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++)
            {
                r[row * 4 + col] =
                    a[row * 4 + 0] * b[0 * 4 + col] +
                    a[row * 4 + 1] * b[1 * 4 + col] +
                    a[row * 4 + 2] * b[2 * 4 + col] +
                    a[row * 4 + 3] * b[3 * 4 + col];
            }
        }
        return r;
    }

    /// <summary>Inverts a rigid-body 4x4 transform [R t; 0 1] -> [R^T -R^T*t; 0 1].</summary>
    public static double[] InvertRigid(double[] m)
    {
        double r00 = m[0], r01 = m[1], r02 = m[2], tx = m[3];
        double r10 = m[4], r11 = m[5], r12 = m[6], ty = m[7];
        double r20 = m[8], r21 = m[9], r22 = m[10], tz = m[11];

        double itx = -(r00 * tx + r10 * ty + r20 * tz);
        double ity = -(r01 * tx + r11 * ty + r21 * tz);
        double itz = -(r02 * tx + r12 * ty + r22 * tz);

        return
        [
            r00, r10, r20, itx,
            r01, r11, r21, ity,
            r02, r12, r22, itz,
            0,   0,   0,   1
        ];
    }

    public static string FormatMatrix(double[] m)
    {
        return string.Join("\n",
            $"[{m[0],10:F4}, {m[1],10:F4}, {m[2],10:F4}, {m[3],10:F4}]",
            $"[{m[4],10:F4}, {m[5],10:F4}, {m[6],10:F4}, {m[7],10:F4}]",
            $"[{m[8],10:F4}, {m[9],10:F4}, {m[10],10:F4}, {m[11],10:F4}]",
            $"[{m[12],10:F4}, {m[13],10:F4}, {m[14],10:F4}, {m[15],10:F4}]");
    }

    /// <summary>
    /// Removes Revit's internal feet-per-meter unit scale (~3.28084 or ~0.00328084) from 3x3 basis columns
    /// while preserving exact rotation and meter translation (tx, ty, tz).
    /// </summary>
    public static (double[] Matrix, double? RemovedScale) NormalizeRevitUnitScale(double[] m)
    {
        double lx = Math.Sqrt(m[0] * m[0] + m[4] * m[4] + m[8] * m[8]);
        double ly = Math.Sqrt(m[1] * m[1] + m[5] * m[5] + m[9] * m[9]);
        double lz = Math.Sqrt(m[2] * m[2] + m[6] * m[6] + m[10] * m[10]);

        bool isMetersToFeet =
            Math.Abs(lx - 3.280839895) < 0.05 &&
            Math.Abs(ly - 3.280839895) < 0.05 &&
            Math.Abs(lz - 3.280839895) < 0.05;

        bool isMmToFeet =
            Math.Abs(lx - 0.003280839895) < 0.0002 &&
            Math.Abs(ly - 0.003280839895) < 0.0002 &&
            Math.Abs(lz - 0.003280839895) < 0.0002;

        if (!isMetersToFeet && !isMmToFeet)
        {
            return (m, null);
        }

        var copy = (double[])m.Clone();
        copy[0] /= lx; copy[4] /= lx; copy[8] /= lx;
        copy[1] /= ly; copy[5] /= ly; copy[9] /= ly;
        copy[2] /= lz; copy[6] /= lz; copy[10] /= lz;
        return (copy, (lx + ly + lz) / 3.0);
    }
}

public class ProjectCoordinatesInfo
{
    public bool HasProjectCoordinates { get; set; }
    public double ProjectBasePointX { get; set; }
    public double ProjectBasePointY { get; set; }
    public double ProjectBasePointZ { get; set; }
    public double SurveyPointX { get; set; }
    public double SurveyPointY { get; set; }
    public double SurveyPointZ { get; set; }
    public double TrueNorthAngleDeg { get; set; }
    public double[]? SharedTransform { get; set; }
}

public class XmlDocumentParseResult
{
    public int SchemaVersion { get; set; } = 1;
    public ProjectCoordinatesInfo ProjectCoordinates { get; set; } = new();
    public List<XmlTransformEntry> Entries { get; set; } = new();
}

public class XmlTransformEntry
{
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public string LinkedFrom { get; set; } = string.Empty;
    public EntryKind Kind { get; set; } = EntryKind.PointCloud;
    public int SchemaVersion { get; set; } = 1;
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
    /// <summary>Row-major 4x4 matrix in meters (Internal Origin for v2, or legacy matrix for v1).</summary>
    public double[] Matrix { get; set; } = MatrixMath.Identity();
    public double[]? InternalMatrix { get; set; }
    public double[]? SharedMatrix { get; set; }
    public double[] EffectiveMatrix { get; set; } = MatrixMath.Identity();
    public double? NormalizedFromScale { get; set; }

    public bool HasSharedMatrix => SharedMatrix != null;
    public bool HasInternalMatrix => InternalMatrix != null;

    public string FormatMatrix() => MatrixMath.FormatMatrix(EffectiveMatrix);
}

public class MappedItem : INotifyPropertyChanged
{
    private string _pcFilePath = string.Empty;
    private string _pcFileName = string.Empty;
    private string _matchType = string.Empty;
    private string _status = "Pending";

    public XmlTransformEntry XmlEntry { get; set; } = new();

    public string XmlName => string.IsNullOrEmpty(XmlEntry.LinkedFrom)
        ? XmlEntry.Name
        : $"{XmlEntry.Name}  (← {XmlEntry.LinkedFrom})";

    public string PcFilePath
    {
        get => _pcFilePath;
        set { _pcFilePath = value; OnPropertyChanged(); }
    }

    public string PcFileName
    {
        get => _pcFileName;
        set { _pcFileName = value; OnPropertyChanged(); }
    }

    public string MatchType
    {
        get => _matchType;
        set { _matchType = value; OnPropertyChanged(); }
    }

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class UnmappedPcFile
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
}

public class PcInspectResult
{
    [JsonPropertyName("format")] public string Format { get; set; } = string.Empty;
    [JsonPropertyName("point_count")] public ulong PointCount { get; set; }
    [JsonPropertyName("offset")] public double[] Offset { get; set; } = new double[3];
    [JsonPropertyName("scale")] public double[] Scale { get; set; } = new double[3];
    [JsonPropertyName("bounds_min")] public double[] BoundsMin { get; set; } = new double[3];
    [JsonPropertyName("bounds_max")] public double[] BoundsMax { get; set; } = new double[3];
    [JsonPropertyName("matrix")] public double[] Matrix { get; set; } = new double[16];
    [JsonPropertyName("scans")] public List<PcScanInfo> Scans { get; set; } = new();
}

public class PcScanInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("point_count")] public ulong PointCount { get; set; }
    [JsonPropertyName("translation")] public double[] Translation { get; set; } = new double[3];
    [JsonPropertyName("matrix")] public double[] Matrix { get; set; } = new double[16];
}
