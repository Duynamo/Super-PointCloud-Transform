using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SuperPCTransform.Models;

public class XmlTransformEntry
{
    public string Name { get; set; } = string.Empty;
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
    /// <summary>Row-major 4x4 matrix in meters.</summary>
    public double[] Matrix { get; set; } =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    public string FormatMatrix()
    {
        return string.Join("\n",
            $"[{Matrix[0],10:F4}, {Matrix[1],10:F4}, {Matrix[2],10:F4}, {Matrix[3],10:F4}]",
            $"[{Matrix[4],10:F4}, {Matrix[5],10:F4}, {Matrix[6],10:F4}, {Matrix[7],10:F4}]",
            $"[{Matrix[8],10:F4}, {Matrix[9],10:F4}, {Matrix[10],10:F4}, {Matrix[11],10:F4}]",
            $"[{Matrix[12],10:F4}, {Matrix[13],10:F4}, {Matrix[14],10:F4}, {Matrix[15],10:F4}]");
    }
}

public class MappedItem : INotifyPropertyChanged
{
    private string _pcFilePath = string.Empty;
    private string _pcFileName = string.Empty;
    private string _matchType = string.Empty;
    private string _status = "Pending";

    public XmlTransformEntry XmlEntry { get; set; } = new();

    public string XmlName => XmlEntry.Name;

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
