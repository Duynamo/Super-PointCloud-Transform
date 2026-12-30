using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SuperPCTransform.Models;
using SuperPCTransform.Services;

namespace SuperPCTransform;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<MappedItem> _mappedItems = new();
    private readonly ObservableCollection<UnmappedPcFile> _unmappedFiles = new();
    private XmlDocumentParseResult _xmlDoc = new();
    private List<XmlTransformEntry> _xmlEntries = new();
    private List<string> _allPcFiles = new();
    private string _pcFolder = string.Empty;
    private string _outputFolder = string.Empty;
    private bool _customOutputFolder;
    private CancellationTokenSource? _inspectCts;

    public MainWindow()
    {
        InitializeComponent();
        DgMapped.ItemsSource = _mappedItems;
        LstUnmapped.ItemsSource = _unmappedFiles;
    }

    private bool IsVizMode => TabMode?.SelectedItem == TabViz;

    private VizOriginMode GetVizOriginMode()
    {
        if (CmbVizOriginMode?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "ProjectBasePoint" => VizOriginMode.ProjectBasePoint,
                "CustomPoint" => VizOriginMode.CustomPoint,
                _ => VizOriginMode.InternalOrigin
            };
        }
        return VizOriginMode.InternalOrigin;
    }

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbLanguage.SelectedItem is ComboBoxItem item && item.Tag is string lang)
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri($"Resources/Strings.{lang}.xaml", UriKind.Relative)
            };
            Application.Current.Resources.MergedDictionaries.Clear();
            Application.Current.Resources.MergedDictionaries.Add(dict);
        }
    }

    private void BtnLoadXml_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "XML Files (*.xml)|*.xml|All Files (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _xmlDoc = XmlTransformParser.ParseDocument(dlg.FileName);
            _xmlEntries = _xmlDoc.Entries;
            UpdateVizOriginInfo();
            RecalculateEffectiveMatrices();
            RunAutoMap();
        }
        catch (OperationCanceledException)
        {
            // Ignore cancelled inspect when switching selection or starting Bake
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "XML Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnSelectPcFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog() != true) return;

        _pcFolder = dlg.FolderName;
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".las", ".laz", ".e57" };
        _allPcFiles = FindPointCloudFiles(dlg.FolderName, exts);

        UpdateDefaultOutputFolder();
        RunAutoMap();

        if (_allPcFiles.Count == 0)
        {
            var otherExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".rcs", ".rcp", ".pts", ".ptx", ".ply", ".xyz" };
            int otherCount = FindPointCloudFiles(dlg.FolderName, otherExts).Count;
            string extra = otherCount > 0
                ? $"\n\nDetected {otherCount} unsupported file(s) (e.g. .rcs/.rcp/.pts). Please export/convert them to .e57, .las, or .laz first."
                : string.Empty;

            TxtStatus.Text = "No .e57 / .las / .laz files found in folder.";
            MessageBox.Show(
                $"No supported Point Cloud files (.e57, .las, .laz) were found in:\n{dlg.FolderName}{extra}",
                "No Point Clouds Found",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        else
        {
            TxtStatus.Text = $"Loaded {_allPcFiles.Count} Point Cloud file(s).";
        }
    }

    private void BtnSelectPcFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Point Cloud (*.e57;*.las;*.laz)|*.e57;*.las;*.laz|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0) return;

        AddPcFiles(dlg.FileNames);
    }

    private void BtnClearPcs_Click(object sender, RoutedEventArgs e)
    {
        _allPcFiles.Clear();
        _unmappedFiles.Clear();
        foreach (var item in _mappedItems)
        {
            item.PcFilePath = string.Empty;
            item.PcFileName = "(Unassigned)";
            item.MatchType = "None";
            item.Status = "Pending";
        }
        TxtStatus.Text = "Cleared all Point Cloud files.";
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".las", ".laz", ".e57" };
        var filesToAdd = new List<string>();
        foreach (string path in dropped)
        {
            if (Directory.Exists(path))
            {
                filesToAdd.AddRange(FindPointCloudFiles(path, exts));
            }
            else if (File.Exists(path) && exts.Contains(Path.GetExtension(path)))
            {
                filesToAdd.Add(path);
            }
        }

        if (filesToAdd.Count > 0)
        {
            AddPcFiles(filesToAdd);
        }
    }

    private void AddPcFiles(IEnumerable<string> filePaths)
    {
        var existing = new HashSet<string>(_allPcFiles, StringComparer.OrdinalIgnoreCase);
        int added = 0;
        string? firstFile = null;

        foreach (string path in filePaths)
        {
            if (File.Exists(path) && existing.Add(path))
            {
                _allPcFiles.Add(path);
                firstFile ??= path;
                added++;
            }
        }

        if (string.IsNullOrEmpty(_pcFolder) && firstFile != null)
        {
            _pcFolder = Path.GetDirectoryName(firstFile) ?? string.Empty;
        }

        UpdateDefaultOutputFolder();
        RunAutoMap();
        TxtStatus.Text = added > 0
            ? $"Added {added} Point Cloud file(s). Total: {_allPcFiles.Count}."
            : $"Total: {_allPcFiles.Count} Point Cloud file(s) (no new files added).";
    }

    private static List<string> FindPointCloudFiles(string rootFolder, HashSet<string> extensions)
    {
        var results = new List<string>();
        var skippedDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Baked_BIM", "Baked_Viz", "Baked_Output"
        };

        var stack = new Stack<string>();
        stack.Push(rootFolder);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (extensions.Contains(Path.GetExtension(file)))
                    {
                        results.Add(file);
                    }
                }

                foreach (string subDir in Directory.EnumerateDirectories(dir))
                {
                    string name = Path.GetFileName(subDir);
                    if (!skippedDirNames.Contains(name))
                    {
                        stack.Push(subDir);
                    }
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private void BtnSelectOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog() != true) return;
        _outputFolder = dlg.FolderName;
        _customOutputFolder = true;
        TxtOutputFolder.Text = _outputFolder;
    }

    private void UpdateDefaultOutputFolder()
    {
        if (_customOutputFolder || string.IsNullOrEmpty(_pcFolder)) return;
        string sub = IsVizMode ? "Baked_Viz" : "Baked_BIM";
        _outputFolder = Path.Combine(_pcFolder, sub);
        TxtOutputFolder.Text = _outputFolder;
    }

    private void TabMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateDefaultOutputFolder();
        RecalculateEffectiveMatrices();
        RefreshSelectedXmlPreview();
    }

    private void CmbVizOriginMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        bool isCustom = GetVizOriginMode() == VizOriginMode.CustomPoint;
        TxtCustomX.IsEnabled = isCustom;
        TxtCustomY.IsEnabled = isCustom;
        TxtCustomZ.IsEnabled = isCustom;
        RecalculateEffectiveMatrices();
        RefreshSelectedXmlPreview();
    }

    private void TxtCustomOrigin_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || GetVizOriginMode() != VizOriginMode.CustomPoint) return;
        RecalculateEffectiveMatrices();
        RefreshSelectedXmlPreview();
    }

    private void UpdateVizOriginInfo()
    {
        if (TxtVizOriginInfo == null) return;
        var pc = _xmlDoc.ProjectCoordinates;
        if (!pc.HasProjectCoordinates)
        {
            TxtVizOriginInfo.Text = $"XML Schema v{_xmlDoc.SchemaVersion} (No <ProjectCoordinates> metadata)";
            return;
        }
        TxtVizOriginInfo.Text =
            $"XML v{_xmlDoc.SchemaVersion} | PBP: ({pc.ProjectBasePointX:F2}, {pc.ProjectBasePointY:F2}, {pc.ProjectBasePointZ:F2}) m | " +
            $"Survey: ({pc.SurveyPointX:F2}, {pc.SurveyPointY:F2}, {pc.SurveyPointZ:F2}) m | True North: {pc.TrueNorthAngleDeg:F2}°";
    }

    private void RecalculateEffectiveMatrices()
    {
        foreach (var entry in _xmlEntries)
        {
            if (!IsVizMode)
            {
                // Tab 1: BIM Coordination (Shared Coordinates)
                if (_xmlDoc.SchemaVersion >= 2 && entry.SharedMatrix == null)
                {
                    entry.EffectiveMatrix = MatrixMath.Identity();
                }
                else
                {
                    entry.EffectiveMatrix = entry.SharedMatrix ?? entry.Matrix;
                }
            }
            else
            {
                // Tab 2: Visualization (3ds Max / Twinmotion near 0,0,0)
                var mode = GetVizOriginMode();
                if (mode == VizOriginMode.InternalOrigin)
                {
                    entry.EffectiveMatrix = entry.InternalMatrix ?? entry.Matrix;
                }
                else if (mode == VizOriginMode.ProjectBasePoint)
                {
                    var pc = _xmlDoc.ProjectCoordinates;
                    if (pc.SharedTransform != null && entry.SharedMatrix != null)
                    {
                        entry.EffectiveMatrix = MatrixMath.Multiply(
                            MatrixMath.InvertRigid(pc.SharedTransform),
                            entry.SharedMatrix);
                    }
                    else
                    {
                        var baseMat = entry.SharedMatrix ?? entry.InternalMatrix ?? entry.Matrix;
                        entry.EffectiveMatrix = MatrixMath.Multiply(
                            MatrixMath.Translation(-pc.ProjectBasePointX, -pc.ProjectBasePointY, -pc.ProjectBasePointZ),
                            baseMat);
                    }
                }
                else
                {
                    double.TryParse(TxtCustomX.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double cx);
                    double.TryParse(TxtCustomY.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double cy);
                    double.TryParse(TxtCustomZ.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double cz);
                    var baseMat = entry.SharedMatrix ?? entry.InternalMatrix ?? entry.Matrix;
                    entry.EffectiveMatrix = MatrixMath.Multiply(MatrixMath.Translation(-cx, -cy, -cz), baseMat);
                }
            }

            entry.OriginX = entry.EffectiveMatrix[3];
            entry.OriginY = entry.EffectiveMatrix[7];
            entry.OriginZ = entry.EffectiveMatrix[11];
        }
    }

    private void RefreshSelectedXmlPreview()
    {
        if (DgMapped?.SelectedItem is MappedItem item)
        {
            UpdateXmlInspectorText(item);
        }
    }

    private void RunAutoMap()
    {
        // Preserve manual mappings made by the user
        var manualByEntry = _mappedItems
            .Where(m => m.MatchType == "Manual" && !string.IsNullOrEmpty(m.PcFilePath))
            .ToDictionary(m => m.XmlEntry, m => m.PcFilePath);

        _mappedItems.Clear();
        _unmappedFiles.Clear();

        if (_xmlEntries.Count == 0)
        {
            foreach (var f in _allPcFiles)
                _unmappedFiles.Add(new UnmappedPcFile { FilePath = f, FileName = Path.GetFileName(f) });
            return;
        }

        var manuallyUsedFiles = new HashSet<string>(manualByEntry.Values, StringComparer.OrdinalIgnoreCase);
        var remainingEntries = _xmlEntries.Where(e => !manualByEntry.ContainsKey(e)).ToList();
        var remainingFiles = _allPcFiles.Where(f => !manuallyUsedFiles.Contains(f)).ToList();

        var (autoMapped, unmapped) = AutoMapperService.Map(remainingEntries, remainingFiles);
        var autoByEntry = autoMapped.ToDictionary(m => m.XmlEntry);

        foreach (var entry in _xmlEntries)
        {
            if (manualByEntry.TryGetValue(entry, out string? manualPath))
            {
                _mappedItems.Add(new MappedItem
                {
                    XmlEntry = entry,
                    PcFilePath = manualPath,
                    PcFileName = Path.GetFileName(manualPath),
                    MatchType = "Manual"
                });
            }
            else if (autoByEntry.TryGetValue(entry, out var autoItem))
            {
                _mappedItems.Add(autoItem);
            }
        }

        foreach (var u in unmapped) _unmappedFiles.Add(u);
    }

    private void BtnChangeFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MappedItem item) return;
        var dlg = new OpenFileDialog { Filter = "Point Cloud (*.e57;*.las;*.laz)|*.e57;*.las;*.laz" };
        if (dlg.ShowDialog() != true) return;

        if (!string.IsNullOrEmpty(item.PcFilePath))
        {
            _unmappedFiles.Add(new UnmappedPcFile { FilePath = item.PcFilePath, FileName = item.PcFileName });
        }

        var existingUnmapped = _unmappedFiles.FirstOrDefault(u => u.FilePath.Equals(dlg.FileName, StringComparison.OrdinalIgnoreCase));
        if (existingUnmapped != null) _unmappedFiles.Remove(existingUnmapped);

        item.PcFilePath = dlg.FileName;
        item.PcFileName = Path.GetFileName(dlg.FileName);
        item.MatchType = "Manual";
        _ = InspectPcFileAsync(item.PcFilePath);
    }

    private void BtnUnmap_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MappedItem item) return;
        if (string.IsNullOrEmpty(item.PcFilePath)) return;

        _unmappedFiles.Add(new UnmappedPcFile { FilePath = item.PcFilePath, FileName = item.PcFileName });
        item.PcFilePath = string.Empty;
        item.PcFileName = "(Unassigned)";
        item.MatchType = "None";
    }

    private void BtnAssign_Click(object sender, RoutedEventArgs e)
    {
        if (DgMapped.SelectedItem is not MappedItem target || LstUnmapped.SelectedItem is not UnmappedPcFile file)
            return;

        if (!string.IsNullOrEmpty(target.PcFilePath))
        {
            _unmappedFiles.Add(new UnmappedPcFile { FilePath = target.PcFilePath, FileName = target.PcFileName });
        }

        _unmappedFiles.Remove(file);
        target.PcFilePath = file.FilePath;
        target.PcFileName = file.FileName;
        target.MatchType = "Manual";
        _ = InspectPcFileAsync(target.PcFilePath);
    }

    private async void DgMapped_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DgMapped.SelectedItem is not MappedItem item) return;
        UpdateXmlInspectorText(item);

        if (!string.IsNullOrEmpty(item.PcFilePath) && File.Exists(item.PcFilePath))
            await InspectPcFileAsync(item.PcFilePath);
        else
            TxtPcInspector.Text = "(No PC file assigned)";
    }

    private void UpdateXmlInspectorText(MappedItem item)
    {
        var entry = item.XmlEntry;
        string modeLabel = IsVizMode ? $"Viz ({GetVizOriginMode()})" : "BIM (Shared)";
        string scaleNote = entry.NormalizedFromScale.HasValue
            ? $" | Unit Scale Fixed: {entry.NormalizedFromScale.Value:F4} -> 1.0000"
            : string.Empty;
        string text = $"Mode: {modeLabel} | Kind: {entry.Kind} | Schema: v{entry.SchemaVersion}{scaleNote}\n" +
                      $"Effective Origin (m): ({entry.OriginX:F4}, {entry.OriginY:F4}, {entry.OriginZ:F4})\n\n" +
                      entry.FormatMatrix();

        if (entry.InternalMatrix != null && entry.SharedMatrix != null && entry.SchemaVersion >= 2)
        {
            text += $"\n\n--- Internal Origin (m): ({entry.InternalMatrix[3]:F4}, {entry.InternalMatrix[7]:F4}, {entry.InternalMatrix[11]:F4}) ---\n" +
                    $"--- Shared Origin (m):   ({entry.SharedMatrix[3]:F4}, {entry.SharedMatrix[7]:F4}, {entry.SharedMatrix[11]:F4}) ---";
        }

        TxtXmlMatrix.Text = text;
    }

    private async void LstUnmapped_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LstUnmapped.SelectedItem is not UnmappedPcFile file) return;
        await InspectPcFileAsync(file.FilePath);
    }

    private async Task InspectPcFileAsync(string path)
    {
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = new CancellationTokenSource();
        var ct = _inspectCts.Token;

        try
        {
            TxtStatus.Text = (string)Application.Current.Resources["StatusInspecting"];
            var info = await RustCliService.InspectAsync(path, ct);
            if (info == null) return;

            var m = info.Matrix;
            string matStr = m.Length == 16
                ? string.Join("\n",
                    $"[{m[0],10:F4}, {m[1],10:F4}, {m[2],10:F4}, {m[3],10:F4}]",
                    $"[{m[4],10:F4}, {m[5],10:F4}, {m[6],10:F4}, {m[7],10:F4}]",
                    $"[{m[8],10:F4}, {m[9],10:F4}, {m[10],10:F4}, {m[11],10:F4}]",
                    $"[{m[12],10:F4}, {m[13],10:F4}, {m[14],10:F4}, {m[15],10:F4}]")
                : "";

            TxtPcInspector.Text = $"Format: {info.Format} | Points: {info.PointCount:N0}\n" +
                                  $"Origin/Offset (m): ({info.Offset[0]:F4}, {info.Offset[1]:F4}, {info.Offset[2]:F4})\n\n" +
                                  matStr;
        }
        catch (OperationCanceledException)
        {
            // Ignore cancelled inspect when switching selection or starting Bake
        }
        catch (Exception ex)
        {
            TxtPcInspector.Text = $"Error: {ex.Message}";
        }
        finally
        {
            TxtStatus.Text = (string)Application.Current.Resources["StatusReady"];
        }
    }

    private async void BtnBakeAll_Click(object sender, RoutedEventArgs e)
    {
        _inspectCts?.Cancel();
        var readyItems = _mappedItems.Where(i => !string.IsNullOrEmpty(i.PcFilePath) && File.Exists(i.PcFilePath)).ToList();
        if (readyItems.Count == 0) return;

        if (!IsVizMode && _xmlDoc.SchemaVersion >= 2 && readyItems.Any(i => i.XmlEntry.SharedMatrix == null))
        {
            MessageBox.Show(
                "One or more XML v2 entries are missing <SharedMatrix4x4>. Cannot bake BIM Shared Coordinates.",
                "Missing Shared Matrix", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (IsVizMode && readyItems.Any(i =>
                Math.Abs(i.XmlEntry.EffectiveMatrix[3]) > 10000.0 ||
                Math.Abs(i.XmlEntry.EffectiveMatrix[7]) > 10000.0 ||
                Math.Abs(i.XmlEntry.EffectiveMatrix[11]) > 10000.0))
        {
            var res = MessageBox.Show(
                "Warning: Target Viz coordinates exceed 10,000 m from (0,0,0), which may cause jitter in 3ds Max / Twinmotion. Continue?",
                "Large Coordinates Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) return;
        }

        BtnBakeAll.IsEnabled = false;
        ProgressBar.Maximum = 100;
        ProgressBar.Value = 0;

        try
        {
            int idx = 0;
            foreach (var item in readyItems)
            {
                idx++;
                item.Status = "0%";
                TxtStatus.Text = $"[{idx}/{readyItems.Count}] {Application.Current.Resources["StatusBaking"]} {item.PcFileName} (0%)";
                string outPath = Path.Combine(_outputFolder, item.PcFileName);

                var progress = new Progress<int>(pct =>
                {
                    ProgressBar.Value = pct;
                    item.Status = $"{pct}%";
                    TxtStatus.Text = $"[{idx}/{readyItems.Count}] {Application.Current.Resources["StatusBaking"]} {item.PcFileName} ({pct}%)";
                });

                await RustCliService.BakeAsync(item.PcFilePath, outPath, item.XmlEntry.EffectiveMatrix, progress);
                item.Status = "Done";
                ProgressBar.Value = 100;
            }
            TxtStatus.Text = (string)Application.Current.Resources["StatusDone"];
        }
        catch (OperationCanceledException)
        {
            // Ignore cancelled inspect when switching selection or starting Bake
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Bake Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnBakeAll.IsEnabled = true;
        }
    }
}
