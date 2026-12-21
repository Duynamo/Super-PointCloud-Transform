using System.Collections.ObjectModel;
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
    private List<XmlTransformEntry> _xmlEntries = new();
    private List<string> _allPcFiles = new();
    private string _outputFolder = string.Empty;
    private CancellationTokenSource? _inspectCts;

    public MainWindow()
    {
        InitializeComponent();
        DgMapped.ItemsSource = _mappedItems;
        LstUnmapped.ItemsSource = _unmappedFiles;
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
            _xmlEntries = XmlTransformParser.Parse(dlg.FileName);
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

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".las", ".laz", ".e57" };
        _allPcFiles = Directory.GetFiles(dlg.FolderName, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => exts.Contains(Path.GetExtension(f)))
            .ToList();

        if (string.IsNullOrEmpty(_outputFolder))
        {
            _outputFolder = Path.Combine(dlg.FolderName, "Baked_Output");
            TxtOutputFolder.Text = _outputFolder;
        }

        RunAutoMap();
    }

    private void BtnSelectOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog();
        if (dlg.ShowDialog() != true) return;
        _outputFolder = dlg.FolderName;
        TxtOutputFolder.Text = _outputFolder;
    }

    private void RunAutoMap()
    {
        _mappedItems.Clear();
        _unmappedFiles.Clear();

        if (_xmlEntries.Count == 0)
        {
            foreach (var f in _allPcFiles)
                _unmappedFiles.Add(new UnmappedPcFile { FilePath = f, FileName = Path.GetFileName(f) });
            return;
        }

        var (mapped, unmapped) = AutoMapperService.Map(_xmlEntries, _allPcFiles);
        foreach (var m in mapped) _mappedItems.Add(m);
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
        TxtXmlMatrix.Text = $"Origin (m): ({item.XmlEntry.OriginX:F4}, {item.XmlEntry.OriginY:F4}, {item.XmlEntry.OriginZ:F4})\n\n" +
                            item.XmlEntry.FormatMatrix();

        if (!string.IsNullOrEmpty(item.PcFilePath) && File.Exists(item.PcFilePath))
            await InspectPcFileAsync(item.PcFilePath);
        else
            TxtPcInspector.Text = "(No PC file assigned)";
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

                await RustCliService.BakeAsync(item.PcFilePath, outPath, item.XmlEntry.Matrix, progress);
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
