using System.IO;
using SuperPCTransform.Models;

namespace SuperPCTransform.Services;

public static class AutoMapperService
{
    public static (List<MappedItem> Mapped, List<UnmappedPcFile> Unmapped) Map(
        List<XmlTransformEntry> xmlEntries,
        List<string> pcFilePaths)
    {
        var mapped = new List<MappedItem>();
        var usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in xmlEntries)
        {
            string normXml = Normalize(Path.GetFileNameWithoutExtension(entry.Name));

            // 1. Exact match
            string? exact = pcFilePaths.FirstOrDefault(p =>
                !usedFiles.Contains(p) &&
                Normalize(Path.GetFileNameWithoutExtension(p)) == normXml);

            if (exact != null)
            {
                usedFiles.Add(exact);
                mapped.Add(new MappedItem
                {
                    XmlEntry = entry,
                    PcFilePath = exact,
                    PcFileName = Path.GetFileName(exact),
                    MatchType = "Exact (100%)"
                });
                continue;
            }

            // 2. Fuzzy match
            string? bestFile = null;
            double bestScore = 0.0;
            foreach (var p in pcFilePaths)
            {
                if (usedFiles.Contains(p)) continue;
                string normPc = Normalize(Path.GetFileNameWithoutExtension(p));
                double score = Similarity(normXml, normPc);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestFile = p;
                }
            }

            if (bestFile != null && bestScore >= 0.45)
            {
                usedFiles.Add(bestFile);
                mapped.Add(new MappedItem
                {
                    XmlEntry = entry,
                    PcFilePath = bestFile,
                    PcFileName = Path.GetFileName(bestFile),
                    MatchType = bestScore < 0.85 ? $"⚠ Fuzzy ({bestScore:P0})" : $"Fuzzy ({bestScore:P0})"
                });
            }
            else
            {
                mapped.Add(new MappedItem
                {
                    XmlEntry = entry,
                    PcFilePath = string.Empty,
                    PcFileName = "(Unassigned)",
                    MatchType = "None"
                });
            }
        }

        var unmapped = pcFilePaths
            .Where(p => !usedFiles.Contains(p))
            .Select(p => new UnmappedPcFile { FilePath = p, FileName = Path.GetFileName(p) })
            .ToList();

        return (mapped, unmapped);
    }

    private static string Normalize(string s)
    {
        return new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    private static double Similarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
        int dist = Levenshtein(a, b);
        int maxLen = Math.Max(a.Length, b.Length);
        return 1.0 - (double)dist / maxLen;
    }

    private static int Levenshtein(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            }
        }
        return d[a.Length, b.Length];
    }
}
