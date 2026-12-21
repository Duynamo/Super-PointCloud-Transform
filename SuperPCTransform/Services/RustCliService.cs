using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using SuperPCTransform.Models;

namespace SuperPCTransform.Services;

public static class RustCliService
{
    public static string FindCliPath()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "pc_transform_cli.exe"),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\engine\target\release\pc_transform_cli.exe")),
            @"C:\Users\95053\Desktop\Hello World\Super PC Transform\engine\target\release\pc_transform_cli.exe"
        ];
        return candidates.FirstOrDefault(File.Exists)
               ?? throw new FileNotFoundException("pc_transform_cli.exe not found. Please build the Rust engine first.");
    }

    public static async Task<PcInspectResult?> InspectAsync(string pcFilePath, CancellationToken ct = default)
    {
        string cli = FindCliPath();
        var psi = new ProcessStartInfo
        {
            FileName = cli,
            Arguments = $"inspect --input \"{pcFilePath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pc_transform_cli.exe");
        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
        string stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        string stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
            throw new Exception($"Inspect failed: {stderr}");

        return JsonSerializer.Deserialize<PcInspectResult>(stdout);
    }

    public static async Task BakeAsync(string inputPath, string outputPath, double[] matrix4x4, IProgress<int>? progress = null)
    {
        string cli = FindCliPath();
        string matArg = string.Join(",", matrix4x4.Select(v => v.ToString("G17", CultureInfo.InvariantCulture)));
        var psi = new ProcessStartInfo
        {
            FileName = cli,
            Arguments = $"bake --input \"{inputPath}\" --output \"{outputPath}\" --matrix \"{matArg}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pc_transform_cli.exe");
        var stderrTask = proc.StandardError.ReadToEndAsync();

        while (!proc.StandardOutput.EndOfStream)
        {
            string? line = await proc.StandardOutput.ReadLineAsync();
            if (line != null && line.StartsWith("PROGRESS:") && int.TryParse(line.AsSpan(9), out int pct))
            {
                progress?.Report(pct);
            }
        }

        string stderr = await stderrTask;
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new Exception($"Bake failed: {stderr}");
    }
}
