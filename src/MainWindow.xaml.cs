using ii.Small;
using MahApps.Metro.Controls;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BigView
{
    // Archive file entry with data
    public class ArchiveFileEntry
    {
        public string FileName { get; set; } = string.Empty;
        public byte[] Data { get; set; } = Array.Empty<byte>();
    }

    // Dropped file info
    public class ExternalFileEntry
    {
        public string FileName { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public byte[] Data { get; set; } = Array.Empty<byte>();
    }

    public class FadeOutSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _fadeOutSamples;
        private readonly long _totalSamples;
        private long _position;

        public FadeOutSampleProvider(ISampleProvider source, long totalSamples, int fadeOutDurationMs = 50)
        {
            _source = source;
            _totalSamples = totalSamples;
            _fadeOutSamples = Math.Max(1, (int)(source.WaveFormat.SampleRate * source.WaveFormat.Channels * fadeOutDurationMs / 1000.0));
            _position = 0;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public void Reset()
        {
            _position = 0;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int samplesRead = _source.Read(buffer, offset, count);

            long fadeStartPosition = _totalSamples - _fadeOutSamples;

            for (int i = 0; i < samplesRead; i++)
            {
                long samplePosition = _position + i;
                if (_totalSamples > 0 && samplePosition >= fadeStartPosition)
                {
                    float fadeProgress = (float)(samplePosition - fadeStartPosition) / _fadeOutSamples;
                    float volume = Math.Max(0, 1.0f - fadeProgress);
                    buffer[offset + i] *= volume;
                }
            }

            _position += samplesRead;
            return samplesRead;
        }
    }

    public partial class MainWindow : Window
    {
        private static readonly HashSet<string> TextPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".ini", ".lua", ".xml", ".xsx", ".xsd"
        };

        private static readonly HashSet<string> AudioPreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".wav", ".mp3"
        };

        private static readonly HashSet<string> ImagePreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".tga", ".png", ".jpg", ".jpeg"
        };

        private Dictionary<TreeViewItem, ArchiveFileEntry> _filePathMap = new();
        private Dictionary<TreeViewItem, ExternalFileEntry> _externalFileMap = new();
        private Dictionary<string, TreeViewItem> _folderNodeMap = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _deletedArchiveFiles = new(StringComparer.OrdinalIgnoreCase);
        private string? _currentArchivePath;
        private List<ArchiveFileEntry>? _currentArchiveFiles;
        private string? _lastOpenFolder;
        private string? _lastSaveFolder;

        // File type filter state
        private HashSet<string> _checkedExtensions = new(StringComparer.OrdinalIgnoreCase);

        // Current file view state
        private byte[]? _currentFileData;
        private ArchiveFileEntry? _currentFileEntry;
        private bool _isHexView = AppSettings.Instance.DefaultView == DefaultViewOption.Hex;

        // Audio playback state
        private DispatcherTimer? _audioPositionTimer;
        private bool _isDraggingAudioSlider = false;
        private WaveOutEvent? _waveOut;
        private WaveStream? _waveStream;
        private WaveStream? _pcmConversionStream;
        private string? _tempAudioFilePath;
        private FadeOutSampleProvider? _fadeOutProvider;
        private TimeSpan _audioTotalDuration = TimeSpan.Zero;
        private int _audioPlaybackGeneration;

        // Drag-drop state
        private System.Windows.Point _dragStartPoint;
        private bool _isDragging = false;

        // Filter debouncing
        private DispatcherTimer? _filterDebounceTimer;

        public MainWindow(string? filePath = null)
        {
            InitializeComponent();

            // Register code page encodings (required for .NET Core/.NET 5+)
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            // Set up title bar theming
            ThemeManager.InitializeWindow(this);

            ApplyFontSettings();
            OptionsWindow.FontSettingsChanged += ApplyFontSettings;
            OptionsWindow.TreeSettingsChanged += OnTreeSettingsChanged;

            // Load file if provided via command line
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                try
                {
                    LoadBigFile(filePath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error opening BIG file:\n{ex.Message}",
                                   "Error",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Error);
                }
            }
        }

        private void ApplyFontSettings()
        {
            var settings = AppSettings.Instance;
            ContentTextBox.FontFamily = new FontFamily(settings.FontFamily);
            ContentTextBox.FontSize = settings.FontSize;
        }

        private void OnTreeSettingsChanged()
        {
            if (!string.IsNullOrEmpty(_currentArchivePath) && _currentArchiveFiles != null)
            {
                BuildTreeView();
            }
        }

        private void OpenMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "BIG Files (*.big)|*.big|All Files (*.*)|*.*",
                Title = "Open BIG Archive File"
            };

            // Set initial directory from last used open folder
            if (!string.IsNullOrEmpty(_lastOpenFolder) && Directory.Exists(_lastOpenFolder))
            {
                dialog.InitialDirectory = _lastOpenFolder;
            }

            if (dialog.ShowDialog() == true)
            {
                // Save the folder for next time
                var folder = Path.GetDirectoryName(dialog.FileName);
                if (!string.IsNullOrEmpty(folder))
                {
                    _lastOpenFolder = folder;
                }

                try
                {
                    LoadBigFile(dialog.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error opening BIG file:\n{ex.Message}",
                                   "Error",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Error);
                }
            }
        }

        private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        private void AboutMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var aboutWindow = new AboutWindow
            {
                Owner = this
            };
            aboutWindow.ShowDialog();
        }

        private void OptionsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var optionsWindow = new OptionsWindow
            {
                Owner = this
            };
            optionsWindow.ShowDialog();
        }

        private void ExtractAllMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_currentArchivePath) || _currentArchiveFiles == null)
            {
                MessageBox.Show("No BIG file is currently open.",
                               "Information",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);
                return;
            }

            // Prompt user for folder
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "Select folder to extract files to"
            };

            // Set initial directory from last used save folder
            if (!string.IsNullOrEmpty(_lastSaveFolder) && Directory.Exists(_lastSaveFolder))
            {
                dialog.InitialDirectory = _lastSaveFolder;
            }

            if (dialog.ShowDialog() != true)
                return;

            var targetFolder = dialog.FolderName;
            _lastSaveFolder = targetFolder;

            try
            {
                if (_currentArchiveFiles.Count == 0)
                {
                    MessageBox.Show("No files found in BIG archive.",
                                   "Information",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Information);
                    return;
                }

                int extractedCount = 0;
                int errorCount = 0;

                foreach (var file in _currentArchiveFiles)
                {
                    try
                    {
                        var targetPath = Path.Combine(targetFolder, file.FileName);
                        var targetDir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(targetDir))
                        {
                            Directory.CreateDirectory(targetDir);
                        }

                        if (file.Data != null)
                        {
                            File.WriteAllBytes(targetPath, file.Data);
                            extractedCount++;
                        }
                        else
                        {
                            errorCount++;
                        }
                    }
                    catch
                    {
                        errorCount++;
                    }
                }

                var message = $"Extracted {extractedCount} files to:\n{targetFolder}";
                if (errorCount > 0)
                {
                    message += $"\n\n{errorCount} files could not be extracted.";
                }

                MessageBox.Show(message,
                               "Extract All Complete",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error extracting files:\n{ex.Message}",
                               "Error",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
            }
        }

        private void SaveMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_currentArchivePath))
            {
                MessageBox.Show("No archive file is currently open.",
                               "Information",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);
                return;
            }

            SaveArchive(_currentArchivePath);
        }

        private void SaveAsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_currentArchivePath))
            {
                MessageBox.Show("No archive file is currently open.",
                               "Information",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = Path.GetFileName(_currentArchivePath),
                Filter = "BIG Files (*.big)|*.big|All Files (*.*)|*.*",
                Title = "Save Archive As"
            };

            if (!string.IsNullOrEmpty(_lastSaveFolder) && Directory.Exists(_lastSaveFolder))
            {
                dialog.InitialDirectory = _lastSaveFolder;
            }

            if (dialog.ShowDialog() == true)
            {
                var folder = Path.GetDirectoryName(dialog.FileName);
                if (!string.IsNullOrEmpty(folder))
                {
                    _lastSaveFolder = folder;
                }

                SaveArchive(dialog.FileName);
            }
        }

        private void SaveArchive(string outputPath)
        {
            if (_currentArchiveFiles == null)
            {
                MessageBox.Show("No archive is currently loaded.",
                               "Error",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
                return;
            }

            try
            {
                var filesToSave = new List<(string FileName, byte[] Data)>();

                foreach (var file in _currentArchiveFiles)
                {
                    if (_deletedArchiveFiles.Contains(file.FileName))
                        continue;

                    filesToSave.Add((file.FileName, file.Data));
                }

                foreach (var kvp in _externalFileMap)
                {
                    var externalEntry = kvp.Value;
                    filesToSave.Add((externalEntry.FileName, externalEntry.Data));
                }

                var processor = new BigProcessor();
                processor.Write(outputPath, filesToSave);

                MessageBox.Show($"Archive saved successfully to:\n{outputPath}",
                               "Success",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);

                LoadBigFile(outputPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error saving archive:\n{ex.Message}",
                               "Error",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
            }
        }

        private void SortAlphabeticallyButton_Click(object sender, RoutedEventArgs e)
        {
            // Rebuild tree with the new sort setting (no need to reload from disk)
            if (!string.IsNullOrEmpty(_currentArchivePath) && _currentArchiveFiles != null)
            {
                BuildTreeView();
            }
        }

        private async void LoadBigFile(string filePath)
        {
            _currentArchivePath = filePath;
            _deletedArchiveFiles.Clear();
            ContentTextBox.Text = string.Empty;
            FileInfoTextBlock.Text = $"Loading: {Path.GetFileName(filePath)}...";
            Title = $"{Path.GetFileName(filePath)} - BigView";

            ExtractAllMenuItem.IsEnabled = false;
            SaveMenuItem.IsEnabled = false;
            SaveAsMenuItem.IsEnabled = false;
            FilterDropdownButton.IsEnabled = false;

            try
            {
                List<ArchiveFileEntry>? archiveFiles = null;

                await Task.Run(() =>
                {
                    var processor = new BigProcessor();
                    var files = processor.Read(filePath);
                    archiveFiles = files.Select(f => new ArchiveFileEntry
                    {
                        FileName = f.FileName,
                        Data = f.Data
                    }).ToList();
                });

                _currentArchiveFiles = archiveFiles;

                if (archiveFiles == null || archiveFiles.Count == 0)
                {
                    MessageBox.Show("No files found in BIG archive.",
                                   "Information",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Information);
                    FilterDropdownButton.IsEnabled = false;
                    FileInfoTextBlock.Text = $"File: {Path.GetFileName(filePath)}";
                    return;
                }

                FileInfoTextBlock.Text = $"File: {Path.GetFileName(filePath)}";

                // Build file type filter
                BuildFileTypeFilter();

                // Enable menu items
                ExtractAllMenuItem.IsEnabled = true;
                SaveMenuItem.IsEnabled = true;
                SaveAsMenuItem.IsEnabled = true;

                // Build tree view (already async)
                BuildTreeView();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading BIG file:\n{ex.Message}",
                               "Error",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
                FileInfoTextBlock.Text = "Error loading file";
            }
        }

        private void BuildFileTypeFilter()
        {
            if (_currentArchiveFiles == null)
                return;

            FilterCheckboxPanel.Children.Clear();
            _checkedExtensions.Clear();

            // Get all unique extensions, sorted alphabetically
            var extensions = _currentArchiveFiles
                .Select(f => Path.GetExtension(f.FileName).ToUpperInvariant())
                .Where(ext => !string.IsNullOrEmpty(ext))
                .Distinct()
                .OrderBy(ext => ext, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Add [All] checkbox at the top
            var allCheckBox = new CheckBox
            {
                Content = "[All]",
                IsChecked = true,
                Margin = new Thickness(2),
                Tag = "ALL",
                FontWeight = FontWeights.Bold
            };
            allCheckBox.SetResourceReference(CheckBox.ForegroundProperty, "MahApps.Brushes.ThemeForeground");
            allCheckBox.SetResourceReference(CheckBoxHelper.CheckGlyphForegroundCheckedProperty, "MahApps.Brushes.ThemeForeground");
            allCheckBox.SetResourceReference(CheckBoxHelper.CheckGlyphForegroundIndeterminateProperty, "MahApps.Brushes.ThemeForeground");
            allCheckBox.Checked += AllFilterCheckBox_Checked;
            allCheckBox.Unchecked += AllFilterCheckBox_Unchecked;
            FilterCheckboxPanel.Children.Add(allCheckBox);

            // Add separator
            FilterCheckboxPanel.Children.Add(new Separator { Margin = new Thickness(0, 2, 0, 2) });

            // Check all extensions by default
            foreach (var ext in extensions)
            {
                _checkedExtensions.Add(ext);

                var checkBox = new CheckBox
                {
                    Content = ext,
                    IsChecked = true,
                    Margin = new Thickness(2),
                    Tag = ext
                };
                checkBox.SetResourceReference(CheckBox.ForegroundProperty, "MahApps.Brushes.ThemeForeground");
                checkBox.SetResourceReference(CheckBoxHelper.CheckGlyphForegroundCheckedProperty, "MahApps.Brushes.ThemeForeground");
                checkBox.Checked += FilterCheckBox_Changed;
                checkBox.Unchecked += FilterCheckBox_Changed;

                FilterCheckboxPanel.Children.Add(checkBox);
            }

            FilterDropdownButton.IsEnabled = extensions.Count > 0;
        }

        private void AllFilterCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            SetAllFilterCheckboxes(true);
        }

        private void AllFilterCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            SetAllFilterCheckboxes(false);
        }

        private void SetAllFilterCheckboxes(bool isChecked)
        {
            foreach (var child in FilterCheckboxPanel.Children)
            {
                if (child is CheckBox checkBox && checkBox.Tag is string tag && tag != "ALL")
                {
                    // Temporarily unhook events to avoid multiple tree rebuilds
                    checkBox.Checked -= FilterCheckBox_Changed;
                    checkBox.Unchecked -= FilterCheckBox_Changed;

                    checkBox.IsChecked = isChecked;

                    if (isChecked)
                    {
                        _checkedExtensions.Add(tag);
                    }
                    else
                    {
                        _checkedExtensions.Remove(tag);
                    }

                    // Rehook events
                    checkBox.Checked += FilterCheckBox_Changed;
                    checkBox.Unchecked += FilterCheckBox_Changed;
                }
            }

            DebounceFilterChange();
        }

        private void FilterCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox checkBox && checkBox.Tag is string ext)
            {
                if (checkBox.IsChecked == true)
                {
                    _checkedExtensions.Add(ext);
                }
                else
                {
                    _checkedExtensions.Remove(ext);
                }

                UpdateAllCheckboxState();
                DebounceFilterChange();
            }
        }

        private void DebounceFilterChange()
        {
            if (_filterDebounceTimer != null)
            {
                _filterDebounceTimer.Stop();
                _filterDebounceTimer.Tick -= FilterDebounceTimer_Tick;
            }

            _filterDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _filterDebounceTimer.Tick += FilterDebounceTimer_Tick;
            _filterDebounceTimer.Start();
        }

        private void FilterDebounceTimer_Tick(object? sender, EventArgs e)
        {
            if (_filterDebounceTimer != null)
            {
                _filterDebounceTimer.Stop();
                _filterDebounceTimer.Tick -= FilterDebounceTimer_Tick;
                _filterDebounceTimer = null;
            }
            BuildTreeView();
        }

        private void UpdateAllCheckboxState()
        {
            // Find the [All] checkbox and update its state
            foreach (var child in FilterCheckboxPanel.Children)
            {
                if (child is CheckBox checkBox && checkBox.Tag is string tag && tag == "ALL")
                {
                    // Temporarily unhook events
                    checkBox.Checked -= AllFilterCheckBox_Checked;
                    checkBox.Unchecked -= AllFilterCheckBox_Unchecked;

                    // Count total extension checkboxes
                    int totalCount = 0;
                    int checkedCount = 0;
                    foreach (var c in FilterCheckboxPanel.Children)
                    {
                        if (c is CheckBox cb && cb.Tag is string t && t != "ALL")
                        {
                            totalCount++;
                            if (cb.IsChecked == true)
                                checkedCount++;
                        }
                    }

                    if (checkedCount == 0)
                        checkBox.IsChecked = false;
                    else if (checkedCount == totalCount)
                        checkBox.IsChecked = true;
                    else
                        checkBox.IsChecked = null; // Indeterminate

                    // Rehook events
                    checkBox.Checked += AllFilterCheckBox_Checked;
                    checkBox.Unchecked += AllFilterCheckBox_Unchecked;
                    break;
                }
            }
        }

        private void BuildTreeView()
        {
            if (_currentArchiveFiles == null || _currentArchivePath == null)
                return;

            FileTreeView.Items.Clear();
            _filePathMap.Clear();
            _externalFileMap.Clear();
            _folderNodeMap.Clear();

            var sortAlphabetically = SortAlphabeticallyButton.IsChecked == true;

            // Build tree structure
            var rootNode = new TreeViewItem
            {
                Header = Path.GetFileName(_currentArchivePath),
                Tag = "ROOT"
            };

            // Get files, optionally sorted and filtered
            var files = sortAlphabetically
                ? _currentArchiveFiles.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase).ToList()
                : _currentArchiveFiles.ToList();

            // Filter by checked extensions
            files = files.Where(f =>
            {
                var ext = Path.GetExtension(f.FileName).ToUpperInvariant();
                return string.IsNullOrEmpty(ext) || _checkedExtensions.Contains(ext);
            }).ToList();

            // Filter out deleted files
            files = files.Where(f => !_deletedArchiveFiles.Contains(f.FileName)).ToList();

            // Build tree asynchronously in batches to keep UI responsive
            BuildTreeViewAsync(rootNode, files);
        }

        private async void BuildTreeViewAsync(TreeViewItem rootNode, List<ArchiveFileEntry> files)
        {
            const int batchSize = 100;

            FileTreeView.Items.Add(rootNode);
            rootNode.IsExpanded = AppSettings.Instance.ExpandArchiveTreeOnLoad;

            int processed = 0;

            foreach (var file in files)
            {
                var parentNode = GetOrCreateFolderNode(rootNode, Path.GetDirectoryName(file.FileName));

                var fileNode = new TreeViewItem
                {
                    Header = Path.GetFileName(file.FileName),
                    Tag = file
                };

                // Add context menu for files
                var contextMenu = new ContextMenu();
                var extractMenuItem = new MenuItem
                {
                    Header = "Extract",
                    Tag = fileNode
                };
                extractMenuItem.Click += ExtractMenuItem_Click;
                contextMenu.Items.Add(extractMenuItem);

                var removeMenuItem = new MenuItem
                {
                    Header = "Remove",
                    Tag = fileNode
                };
                removeMenuItem.Click += RemoveArchiveFileMenuItem_Click;
                contextMenu.Items.Add(removeMenuItem);

                fileNode.ContextMenu = contextMenu;

                parentNode.Items.Add(fileNode);
                _filePathMap[fileNode] = file;

                processed++;

                if (processed % batchSize == 0)
                {
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
            }

            ScrollTreeViewToTop();
        }

        private TreeViewItem GetOrCreateFolderNode(TreeViewItem rootNode, string? folderPath)
        {
            if (string.IsNullOrEmpty(folderPath))
                return rootNode;

            folderPath = folderPath.Replace('/', '\\');

            if (_folderNodeMap.TryGetValue(folderPath, out var existingNode))
                return existingNode;

            TreeViewItem parentNode = rootNode;
            var currentPath = string.Empty;

            foreach (var part in folderPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                currentPath = string.IsNullOrEmpty(currentPath) ? part : $"{currentPath}\\{part}";

                if (_folderNodeMap.TryGetValue(currentPath, out var folderNode))
                {
                    parentNode = folderNode;
                    continue;
                }

                folderNode = new TreeViewItem
                {
                    Header = part,
                    Tag = currentPath,
                    IsExpanded = AppSettings.Instance.ExpandArchiveTreeOnLoad
                };

                parentNode.Items.Add(folderNode);
                _folderNodeMap[currentPath] = folderNode;
                parentNode = folderNode;
            }

            return parentNode;
        }

        private void ShowHexContent(byte[] fileData, string fileName)
        {
            TextScrollViewer.Visibility = Visibility.Visible;
            ImageContentGrid.Visibility = Visibility.Collapsed;
            AudioContentGrid.Visibility = Visibility.Collapsed;
            ContentTextBox.Text = FormatHexDump(fileData, fileName);
            TextScrollViewer.ScrollToHome();
        }

        private void ShowTextContent(string content)
        {
            TextScrollViewer.Visibility = Visibility.Visible;
            ImageContentGrid.Visibility = Visibility.Collapsed;
            AudioContentGrid.Visibility = Visibility.Collapsed;
            ContentTextBox.Text = content;
            TextScrollViewer.ScrollToHome();
        }

        private void ScrollTreeViewToTop()
        {
            var sv = GetScrollViewer(FileTreeView);
            if (sv != null)
                sv.ScrollToTop();
        }

        public static ScrollViewer? GetScrollViewer(DependencyObject o)
        {
            if (o is ScrollViewer sv)
                return sv;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            {
                var child = VisualTreeHelper.GetChild(o, i);
                var result = GetScrollViewer(child);
                if (result != null)
                    return result;
            }
            return null;
        }

        private void FileTreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            StopAudio(disposeResources: true);

            if (e.NewValue is TreeViewItem selectedItem)
            {
                if (_filePathMap.TryGetValue(selectedItem, out var fileEntry))
                {
                    DisplayFileContent(fileEntry);
                }
                else if (_externalFileMap.TryGetValue(selectedItem, out var externalEntry))
                {
                    DisplayExternalFileContent(externalEntry);
                }
                else
                {
                    ContentTextBox.Text = string.Empty;
                    FileInfoTextBlock.Text = $"Directory: {selectedItem.Header}";
                    TextScrollViewer.ScrollToHome();
                }
            }
        }

        private void FileTreeView_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(null);
            _isDragging = false;
        }

        private void FileTreeView_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Delete)
            {
                if (FileTreeView.SelectedItem is TreeViewItem selectedItem)
                {
                    if (_externalFileMap.ContainsKey(selectedItem))
                    {
                        RemoveExternalFile(selectedItem);
                        e.Handled = true;
                    }
                    else if (_filePathMap.ContainsKey(selectedItem))
                    {
                        RemoveArchiveFile(selectedItem);
                        e.Handled = true;
                    }
                }
            }
        }

        private void FileTreeView_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
            {
                _isDragging = false;
                return;
            }

            System.Windows.Point currentPosition = e.GetPosition(null);
            System.Windows.Vector diff = _dragStartPoint - currentPosition;

            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                if (_isDragging)
                    return;

                var treeViewItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
                if (treeViewItem == null)
                    return;

                if (!_filePathMap.TryGetValue(treeViewItem, out var fileEntry))
                    return;

                var fileData = fileEntry.Data;
                if (fileData == null || fileData.Length == 0)
                    return;

                _isDragging = true;

                try
                {
                    var fileName = fileEntry.FileName;
                    var tempPath = Path.Combine(Path.GetTempPath(), fileName);
                    File.WriteAllBytes(tempPath, fileData);

                    var dataObject = new DataObject();
                    dataObject.SetFileDropList(new System.Collections.Specialized.StringCollection { tempPath });

                    DragDrop.DoDragDrop(treeViewItem, dataObject, DragDropEffects.Copy);
                }
                catch
                {
                    // :(
                }
                finally
                {
                    _isDragging = false;
                }
            }
        }

        private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T t)
                    return t;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void FileTreeView_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;

            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            // Find the TreeViewItem under the mouse
            var targetItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
            if (targetItem == null)
                return;

            // Check if it's a folder via string Tag (path) or "ROOT"
            // Files have ArchiveFileEntry as Tag or are in _filePathMap or _externalFileMap
            if (_filePathMap.ContainsKey(targetItem) || _externalFileMap.ContainsKey(targetItem))
            {
                // This is a file - don't allow drop
                return;
            }

            // It's a folder or root - allow drop
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private void FileTreeView_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            // Find the target TreeViewItem (folder)
            var targetItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
            if (targetItem == null)
                return;

            // Don't allow drop on files
            if (_filePathMap.ContainsKey(targetItem) || _externalFileMap.ContainsKey(targetItem))
                return;

            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null || files.Length == 0)
                return;

            foreach (var filePath in files)
            {
                try
                {
                    // Only handle files, not directories
                    if (!File.Exists(filePath))
                        continue;

                    var fileName = Path.GetFileName(filePath);
                    var fileData = File.ReadAllBytes(filePath);

                    var archiveFileName = fileName;
                    if (targetItem.Tag is string folderPath && folderPath != "ROOT")
                    {
                        archiveFileName = $"{folderPath}\\{fileName}";
                    }

                    var externalEntry = new ExternalFileEntry
                    {
                        FileName = archiveFileName,
                        RelativePath = archiveFileName,
                        Data = fileData
                    };

                    // Create tree node for the dropped file
                    var fileNode = new TreeViewItem
                    {
                        Header = $"📎 {fileName}",
                        Tag = externalEntry
                    };

                    var contextMenu = new ContextMenu();
                    var removeMenuItem = new MenuItem
                    {
                        Header = "Remove",
                        Tag = fileNode
                    };
                    removeMenuItem.Click += RemoveExternalFileMenuItem_Click;
                    contextMenu.Items.Add(removeMenuItem);
                    fileNode.ContextMenu = contextMenu;

                    targetItem.Items.Add(fileNode);
                    _externalFileMap[fileNode] = externalEntry;

                    targetItem.IsExpanded = true;

                    fileNode.IsSelected = true;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error loading file '{Path.GetFileName(filePath)}':\n{ex.Message}",
                                   "Error",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Error);
                }
            }

            e.Handled = true;
        }

        private void RemoveExternalFileMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem || menuItem.Tag is not TreeViewItem treeViewItem)
                return;

            RemoveExternalFile(treeViewItem);
        }

        private void RemoveExternalFile(TreeViewItem treeViewItem)
        {
            if (!_externalFileMap.ContainsKey(treeViewItem))
                return;

            _externalFileMap.Remove(treeViewItem);

            var parent = treeViewItem.Parent as TreeViewItem;
            parent?.Items.Remove(treeViewItem);

            ClearPreviewIfSelected(treeViewItem);
        }

        private void RemoveArchiveFileMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem || menuItem.Tag is not TreeViewItem treeViewItem)
                return;

            RemoveArchiveFile(treeViewItem);
        }

        private void RemoveArchiveFile(TreeViewItem treeViewItem)
        {
            if (!_filePathMap.TryGetValue(treeViewItem, out var fileEntry))
                return;

            _deletedArchiveFiles.Add(fileEntry.FileName);

            _filePathMap.Remove(treeViewItem);

            var parent = treeViewItem.Parent as TreeViewItem;
            parent?.Items.Remove(treeViewItem);

            ClearPreviewIfSelected(treeViewItem);
        }

        private void ClearPreviewIfSelected(TreeViewItem treeViewItem)
        {
            if (treeViewItem.IsSelected)
            {
                _currentFileData = null;
                _currentFileEntry = null;
                ContentTextBox.Text = string.Empty;
                FileInfoTextBlock.Text = "No file selected";
                ViewTogglePanel.Visibility = Visibility.Collapsed;
                TextScrollViewer.Visibility = Visibility.Visible;
                ImageContentGrid.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Collapsed;
            }
        }

        private void ExtractMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem menuItem || menuItem.Tag is not TreeViewItem treeViewItem)
                return;

            if (!_filePathMap.TryGetValue(treeViewItem, out var fileEntry))
            {
                MessageBox.Show("Please select a file to extract.",
                               "Information",
                               MessageBoxButton.OK,
                               MessageBoxImage.Information);
                return;
            }

            var fileData = fileEntry.Data;
            if (fileData == null || fileData.Length == 0)
            {
                MessageBox.Show("Could not read file data from archive.",
                               "Error",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
                return;
            }

            var fileName = fileEntry.FileName;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                FileName = fileName,
                Filter = "All Files (*.*)|*.*",
                Title = "Extract File"
            };

            // Set initial directory from last used save folder
            if (!string.IsNullOrEmpty(_lastSaveFolder) && Directory.Exists(_lastSaveFolder))
            {
                dialog.InitialDirectory = _lastSaveFolder;
            }

            if (dialog.ShowDialog() == true)
            {
                // Save the folder for next time
                var folder = Path.GetDirectoryName(dialog.FileName);
                if (!string.IsNullOrEmpty(folder))
                {
                    _lastSaveFolder = folder;
                }

                try
                {
                    File.WriteAllBytes(dialog.FileName, fileData);
                    MessageBox.Show($"File extracted successfully to:\n{dialog.FileName}",
                                   "Success",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error extracting file:\n{ex.Message}",
                                   "Error",
                                   MessageBoxButton.OK,
                                   MessageBoxImage.Error);
                }
            }
        }

        private void ViewToggle_Checked(object sender, RoutedEventArgs e)
        {
            if (_currentFileEntry == null || _currentFileData == null)
                return;

            if (!SupportsViewToggle(_currentFileEntry.FileName))
                return;

            _isHexView = HexViewButton.IsChecked == true;

            if (_isHexView)
            {
                ShowHexView();
            }
            else
            {
                ShowPreviewView();
            }
        }

        private void ShowHexView()
        {
            if (_currentFileData == null || _currentFileEntry == null)
                return;

            StopAudio(disposeResources: true);

            TextScrollViewer.Visibility = Visibility.Visible;
            ImageContentGrid.Visibility = Visibility.Collapsed;
            AudioContentGrid.Visibility = Visibility.Collapsed;

            ContentTextBox.Text = FormatHexDump(_currentFileData, _currentFileEntry.FileName);
            TextScrollViewer.ScrollToHome();
        }

        private void ShowPreviewView()
        {
            if (_currentFileEntry == null)
                return;

            // Re-display the file content in preview mode
            _isHexView = false;
            DisplayFileContentInternal(_currentFileEntry, _currentFileData);
        }

        private void DisplayFileContent(ArchiveFileEntry fileEntry)
        {
            try
            {
                var fileName = fileEntry.FileName;
                FileInfoTextBlock.Text = $"File: {fileName}";

                byte[]? fileData = fileEntry.Data;

                if (fileData == null || fileData.Length == 0)
                {
                    TextScrollViewer.Visibility = Visibility.Visible;
                    ImageContentGrid.Visibility = Visibility.Collapsed;
                    AudioContentGrid.Visibility = Visibility.Collapsed;
                    ContentTextBox.Text = "(empty file)";
                    ViewTogglePanel.Visibility = Visibility.Collapsed;
                    TextScrollViewer.ScrollToHome();
                    return;
                }

                // Store current file data for view toggling
                _currentFileData = fileData;
                _currentFileEntry = fileEntry;

                var supportsToggle = SupportsViewToggle(fileName);
                ViewTogglePanel.Visibility = supportsToggle ? Visibility.Visible : Visibility.Collapsed;

                if (_isHexView || !supportsToggle)
                {
                    HexViewButton.IsChecked = true;
                    ShowHexView();
                }
                else
                {
                    PreviewViewButton.IsChecked = true;
                    DisplayFileContentInternal(fileEntry, fileData);
                }
            }
            catch (Exception ex)
            {
                ContentTextBox.Text = $"Error reading file:\n{ex.Message}\n\nStack trace:\n{ex.StackTrace}";
                TextScrollViewer.ScrollToHome();
            }
        }

        private void DisplayExternalFileContent(ExternalFileEntry externalEntry)
        {
            try
            {
                FileInfoTextBlock.Text = $"External File: {externalEntry.RelativePath}";

                var fileData = externalEntry.Data;

                if (fileData == null || fileData.Length == 0)
                {
                    TextScrollViewer.Visibility = Visibility.Visible;
                    ImageContentGrid.Visibility = Visibility.Collapsed;
                    AudioContentGrid.Visibility = Visibility.Collapsed;
                    ContentTextBox.Text = "(empty file)";
                    ViewTogglePanel.Visibility = Visibility.Collapsed;
                    TextScrollViewer.ScrollToHome();
                    return;
                }

                var tempEntry = new ArchiveFileEntry
                {
                    FileName = externalEntry.RelativePath,
                    Data = fileData
                };

                _currentFileData = fileData;
                _currentFileEntry = tempEntry;

                var supportsToggle = SupportsViewToggle(tempEntry.FileName);
                ViewTogglePanel.Visibility = supportsToggle ? Visibility.Visible : Visibility.Collapsed;

                if (_isHexView || !supportsToggle)
                {
                    HexViewButton.IsChecked = true;
                    ShowHexView();
                }
                else
                {
                    PreviewViewButton.IsChecked = true;
                    DisplayFileContentInternal(tempEntry, fileData);
                }
            }
            catch (Exception ex)
            {
                TextScrollViewer.Visibility = Visibility.Visible;
                ImageContentGrid.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Collapsed;
                ContentTextBox.Text = $"Error reading file:\n{ex.Message}\n\nStack trace:\n{ex.StackTrace}";
                TextScrollViewer.ScrollToHome();
            }
        }

        private void DisplayFileContentInternal(ArchiveFileEntry fileEntry, byte[]? fileData)
        {
            try
            {
                var fileName = fileEntry.FileName;

                if (fileData == null || fileData.Length == 0)
                {
                    ShowTextContent("(empty file)");
                    return;
                }

                if (IsTextPreviewFile(fileName))
                {
                    ShowTextContent(DecodeTextContent(fileData));
                    return;
                }

                if (IsAudioPreviewFile(fileName))
                {
                    DisplayAudio(fileData, Path.GetExtension(fileName).ToLower());
                    return;
                }

                if (IsImagePreviewFile(fileName))
                {
                    DisplayImage(fileData, Path.GetExtension(fileName).ToLower());
                    return;
                }

                ShowHexContent(fileData, fileName);
            }
            catch (Exception ex)
            {
                TextScrollViewer.Visibility = Visibility.Visible;
                ImageContentGrid.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Collapsed;
                ContentTextBox.Text = $"Error reading file:\n{ex.Message}\n\nStack trace:\n{ex.StackTrace}";
                TextScrollViewer.ScrollToHome();
            }
        }

        private static bool IsTextPreviewFile(string fileName)
        {
            return TextPreviewExtensions.Contains(Path.GetExtension(fileName));
        }

        private static bool IsAudioPreviewFile(string fileName)
        {
            return AudioPreviewExtensions.Contains(Path.GetExtension(fileName));
        }

        private static bool IsImagePreviewFile(string fileName)
        {
            return ImagePreviewExtensions.Contains(Path.GetExtension(fileName));
        }

        private static bool SupportsViewToggle(string fileName)
        {
            return IsTextPreviewFile(fileName)
                || IsAudioPreviewFile(fileName)
                || IsImagePreviewFile(fileName);
        }

        private static string DecodeTextContent(byte[] fileData)
        {
            if (fileData.Length >= 3 && fileData[0] == 0xEF && fileData[1] == 0xBB && fileData[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(fileData, 3, fileData.Length - 3);
            }

            if (fileData.Length >= 2 && fileData[0] == 0xFF && fileData[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(fileData, 2, fileData.Length - 2);
            }

            try
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                    .GetString(fileData);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1252).GetString(fileData);
            }
        }

        private void DisplayImage(byte[] imageData, string extension)
        {
            try
            {
                ContentImage.Source = null;

                if (ZoomSlider != null)
                {
                    ZoomSlider.Value = 1.0;
                }
                if (ImageScaleTransform != null)
                {
                    ImageScaleTransform.ScaleX = 1.0;
                    ImageScaleTransform.ScaleY = 1.0;
                }
                if (ZoomValueTextBlock != null)
                {
                    ZoomValueTextBlock.Text = "100%";
                }

                TextScrollViewer.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Collapsed;
                ImageContentGrid.Visibility = Visibility.Visible;

                BitmapSource? bitmapImage = null;
                string? imageInfo = null;

                if (extension == ".bmp")
                {
                    // Stream will be disposed when BitmapImage is garbage collected
                    var memoryStream = new MemoryStream(imageData);
                    var bmpImage = new BitmapImage();
                    bmpImage.BeginInit();
                    bmpImage.StreamSource = memoryStream;
                    bmpImage.CacheOption = BitmapCacheOption.OnLoad;
                    bmpImage.EndInit();
                    bmpImage.Freeze();
                    bitmapImage = bmpImage;
                    imageInfo = $"BMP Image: {bmpImage.PixelWidth}x{bmpImage.PixelHeight}";
                }
                else if (extension is ".tga" or ".png" or ".jpg" or ".jpeg")
                {
                    using var image = SixLabors.ImageSharp.Image.Load<Rgba32>(imageData);
                    bitmapImage = ConvertImageSharpRgba32ToBitmapImage(image);
                    imageInfo = $"{extension.TrimStart('.').ToUpperInvariant()} Image: {image.Width}x{image.Height}";
                }

                if (bitmapImage != null)
                {
                    ContentImage.Source = bitmapImage;
                    if (!string.IsNullOrEmpty(imageInfo))
                    {
                        FileInfoTextBlock.Text = imageInfo;
                    }
                }
                else
                {
                    TextScrollViewer.Visibility = Visibility.Visible;
                    ImageContentGrid.Visibility = Visibility.Collapsed;
                    AudioContentGrid.Visibility = Visibility.Collapsed;
                    ContentTextBox.Text = $"Could not display image: {extension}\n\n{imageInfo ?? ""}";
                    TextScrollViewer.ScrollToHome();
                }
            }
            catch (Exception ex)
            {
                TextScrollViewer.Visibility = Visibility.Visible;
                ImageContentGrid.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Collapsed;
                ContentTextBox.Text = $"Error displaying image:\n{ex.Message}\n\nStack trace:\n{ex.StackTrace}";
                TextScrollViewer.ScrollToHome();
            }
        }
        private BitmapSource ConvertImageSharpRgba32ToBitmapImage(Image<Rgba32> image)
        {
            using var bgraImage = image.CloneAs<Bgra32>();

            var width = bgraImage.Width;
            var height = bgraImage.Height;
            var dpi = 96d;
            var stride = width * 4;

            var pixelStructs = new Bgra32[width * height];
            bgraImage.CopyPixelDataTo(pixelStructs);

            var pixelBytes = MemoryMarshal.AsBytes(pixelStructs.AsSpan()).ToArray();

            var bitmap = BitmapSource.Create(
                width,
                height,
                dpi,
                dpi,
                PixelFormats.Bgra32,
                null,
                pixelBytes,
                stride);

            bitmap.Freeze();
            return bitmap;
        }

        private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ImageScaleTransform != null)
            {
                ImageScaleTransform.ScaleX = e.NewValue;
                ImageScaleTransform.ScaleY = e.NewValue;

                if (ZoomValueTextBlock != null)
                {
                    ZoomValueTextBlock.Text = $"{(int)(e.NewValue * 100)}%";
                }
            }
        }

        private void DisplayAudio(byte[] audioData, string extension)
        {
            try
            {
                StopAudio(disposeResources: true);

                TextScrollViewer.Visibility = Visibility.Collapsed;
                ImageContentGrid.Visibility = Visibility.Collapsed;
                AudioContentGrid.Visibility = Visibility.Visible;

                PlayButton.IsEnabled = false;
                PauseButton.IsEnabled = false;
                StopButton.IsEnabled = false;
                AudioPositionSlider.Value = 0;
                CurrentTimeTextBlock.Text = "00:00";
                TotalTimeTextBlock.Text = "00:00";

                var sampleProvider = OpenAudioSampleProvider(audioData, extension, out _audioTotalDuration);

                long totalSamples = GetTotalSampleCount(_audioTotalDuration, sampleProvider.WaveFormat);
                _fadeOutProvider = new FadeOutSampleProvider(sampleProvider, totalSamples);

                _waveOut = new WaveOutEvent();
                _waveOut.Init(_fadeOutProvider);
                var playbackGeneration = _audioPlaybackGeneration;
                _waveOut.PlaybackStopped += (sender, e) => WaveOut_PlaybackStopped(sender, e, playbackGeneration);

                TotalTimeTextBlock.Text = FormatTimeSpan(_audioTotalDuration);
                AudioPositionSlider.Maximum = _audioTotalDuration.TotalSeconds;

                PlayButton.IsEnabled = true;
                PauseButton.IsEnabled = false;
                StopButton.IsEnabled = false;

                FileInfoTextBlock.Text = $"{extension.TrimStart('.').ToUpperInvariant()} Audio File ({audioData.Length} bytes)";
            }
            catch (Exception ex)
            {
                TextScrollViewer.Visibility = Visibility.Visible;
                AudioContentGrid.Visibility = Visibility.Collapsed;
                ContentTextBox.Text = $"Error loading audio:\n{ex.Message}\n\nStack trace:\n{ex.StackTrace}";
                TextScrollViewer.ScrollToHome();

                StopAudio(disposeResources: true);
                PlayButton.IsEnabled = false;
                PauseButton.IsEnabled = false;
                StopButton.IsEnabled = false;
            }
        }

        private ISampleProvider OpenAudioSampleProvider(byte[] audioData, string extension, out TimeSpan duration)
        {
            return extension == ".mp3"
                ? OpenMp3SampleProvider(audioData, out duration)
                : OpenWavSampleProvider(audioData, out duration);
        }

        private ISampleProvider OpenMp3SampleProvider(byte[] audioData, out TimeSpan duration)
        {
            var memoryStream = new MemoryStream(audioData);
            try
            {
                _waveStream = new Mp3FileReader(memoryStream);
                duration = _waveStream.TotalTime;
                return _waveStream.ToSampleProvider();
            }
            catch (Exception)
            {
                DisposeAudioStreams();

                _tempAudioFilePath = Path.Combine(Path.GetTempPath(), $"bigview_{Guid.NewGuid():N}.mp3");
                File.WriteAllBytes(_tempAudioFilePath, audioData);
                _waveStream = new MediaFoundationReader(_tempAudioFilePath);
                duration = _waveStream.TotalTime;
                return _waveStream.ToSampleProvider();
            }
        }

        private ISampleProvider OpenWavSampleProvider(byte[] audioData, out TimeSpan duration)
        {
            var memoryStream = new MemoryStream(audioData);
            _waveStream = new WaveFileReader(memoryStream);
            duration = _waveStream.TotalTime;

            if (CanConvertDirectlyToSampleProvider(_waveStream.WaveFormat))
            {
                return _waveStream.ToSampleProvider();
            }

            try
            {
                _pcmConversionStream = WaveFormatConversionStream.CreatePcmStream(_waveStream);
                return _pcmConversionStream.ToSampleProvider();
            }
            catch (Exception)
            {
                DisposeAudioStreams();

                _tempAudioFilePath = Path.Combine(Path.GetTempPath(), $"bigview_{Guid.NewGuid():N}.wav");
                File.WriteAllBytes(_tempAudioFilePath, audioData);
                _waveStream = new MediaFoundationReader(_tempAudioFilePath);
                duration = _waveStream.TotalTime;
                return _waveStream.ToSampleProvider();
            }
        }

        private static bool CanConvertDirectlyToSampleProvider(WaveFormat format)
        {
            return format.Encoding switch
            {
                WaveFormatEncoding.Pcm => true,
                WaveFormatEncoding.IeeeFloat => true,
                WaveFormatEncoding.MuLaw => true,
                WaveFormatEncoding.ALaw => true,
                _ => false,
            };
        }

        private static long GetTotalSampleCount(TimeSpan duration, WaveFormat format)
        {
            if (duration.TotalSeconds <= 0 || format.SampleRate <= 0)
                return 0;

            return (long)(duration.TotalSeconds * format.SampleRate * format.Channels);
        }

        private void DisposeAudioStreams()
        {
            if (_pcmConversionStream != null)
            {
                _pcmConversionStream.Dispose();
                _pcmConversionStream = null;
                _waveStream = null;
            }
            else if (_waveStream != null)
            {
                _waveStream.Dispose();
                _waveStream = null;
            }

            if (_tempAudioFilePath != null)
            {
                try
                {
                    File.Delete(_tempAudioFilePath);
                }
                catch
                {
                    // Temp file may still be in use briefly on Windows.
                }

                _tempAudioFilePath = null;
            }
        }

        private void WaveOut_PlaybackStopped(object? sender, StoppedEventArgs e, int playbackGeneration)
        {
            Dispatcher.Invoke(() =>
            {
                if (playbackGeneration != _audioPlaybackGeneration)
                    return;

                StopAudioPositionTimer();

                if (_waveStream != null)
                {
                    _waveStream.Position = 0;
                }

                _fadeOutProvider?.Reset();

                AudioPositionSlider.Value = 0;
                CurrentTimeTextBlock.Text = "00:00";

                PlayButton.IsEnabled = true;
                PauseButton.IsEnabled = false;
                StopButton.IsEnabled = false;
            });
        }

        private void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_waveOut != null && _waveStream != null)
            {
                _waveOut.Play();
                PlayButton.IsEnabled = false;
                PauseButton.IsEnabled = true;
                StopButton.IsEnabled = true;

                StartAudioPositionTimer();
            }
        }

        private void PauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_waveOut != null)
            {
                _waveOut.Pause();
                PlayButton.IsEnabled = true;
                PauseButton.IsEnabled = false;
                StopButton.IsEnabled = true;

                StopAudioPositionTimer();
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            StopAudio();
        }

        private void StopAudio(bool disposeResources = false)
        {
            _audioPlaybackGeneration++;
            StopAudioPositionTimer();

            try
            {
                if (_waveOut != null)
                {
                    _waveOut.Stop();
                    if (disposeResources)
                    {
                        _waveOut.Dispose();
                        _waveOut = null;
                    }
                }

                if (disposeResources)
                {
                    DisposeAudioStreams();
                    _fadeOutProvider = null;
                }
                else if (_waveStream != null)
                {
                    // Reset stream position for replay
                    _waveStream.Position = 0;
                    if (_pcmConversionStream != null)
                    {
                        _pcmConversionStream.Position = 0;
                    }
                    _fadeOutProvider?.Reset();
                }
            }
            catch { }

            AudioPositionSlider.Value = 0;
            CurrentTimeTextBlock.Text = "00:00";

            // Reset button states
            PlayButton.IsEnabled = true;
            PauseButton.IsEnabled = false;
            StopButton.IsEnabled = false;
        }

        private void StartAudioPositionTimer()
        {
            StopAudioPositionTimer();

            _audioPositionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _audioPositionTimer.Tick += AudioPositionTimer_Tick;
            _audioPositionTimer.Start();
        }

        private void StopAudioPositionTimer()
        {
            if (_audioPositionTimer != null)
            {
                _audioPositionTimer.Stop();
                _audioPositionTimer.Tick -= AudioPositionTimer_Tick;
                _audioPositionTimer = null;
            }
        }

        private void AudioPositionTimer_Tick(object? sender, EventArgs e)
        {
            if (!_isDraggingAudioSlider && _waveStream != null)
            {
                var position = _waveStream.CurrentTime;
                CurrentTimeTextBlock.Text = FormatTimeSpan(position);
                AudioPositionSlider.Value = position.TotalSeconds;
            }
        }

        private void AudioPositionSlider_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _isDraggingAudioSlider = true;
        }

        private void AudioPositionSlider_PreviewMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_isDraggingAudioSlider && _waveStream != null)
            {
                _isDraggingAudioSlider = false;
                var newPosition = TimeSpan.FromSeconds(AudioPositionSlider.Value);
                _waveStream.CurrentTime = newPosition;
                CurrentTimeTextBlock.Text = FormatTimeSpan(newPosition);
            }
        }

        private void AudioPositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isDraggingAudioSlider && _waveStream != null)
            {
                var newPosition = TimeSpan.FromSeconds(e.NewValue);
                CurrentTimeTextBlock.Text = FormatTimeSpan(newPosition);
            }
        }

        private string FormatTimeSpan(TimeSpan timeSpan)
        {
            if (timeSpan.TotalHours >= 1)
            {
                return $"{(int)timeSpan.TotalHours:D2}:{timeSpan.Minutes:D2}:{timeSpan.Seconds:D2}";
            }
            else
            {
                return $"{timeSpan.Minutes:D2}:{timeSpan.Seconds:D2}";
            }
        }

        private string FormatHexDump(byte[] data, string filePath)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Binary file: {filePath}");
            sb.AppendLine($"File size: {data.Length} bytes");
            sb.AppendLine();
            sb.AppendLine("Hex dump:");
            sb.AppendLine();

            const int bytesPerLine = 16;
            const int maxBytes = 1024 * 16; // Limit to first 16KB for performance

            int bytesToShow = Math.Min(data.Length, maxBytes);

            for (int i = 0; i < bytesToShow; i += bytesPerLine)
            {
                // Offset
                sb.Append($"{i:X8}  ");

                // Hex bytes
                for (int j = 0; j < bytesPerLine; j++)
                {
                    if (i + j < bytesToShow)
                    {
                        sb.Append($"{data[i + j]:X2} ");
                    }
                    else
                    {
                        sb.Append("   ");
                    }

                    // Spacing after 8 bytes
                    if (j == 7)
                    {
                        sb.Append(" ");
                    }
                }

                sb.Append(" |");

                // ASCII representation
                for (int j = 0; j < bytesPerLine && i + j < bytesToShow; j++)
                {
                    byte b = data[i + j];
                    char c = (b >= 32 && b < 127) ? (char)b : '.';
                    sb.Append(c);
                }

                sb.AppendLine("|");
            }

            if (data.Length > maxBytes)
            {
                sb.AppendLine();
                sb.AppendLine($"... ({data.Length - maxBytes} more bytes not shown)");
            }

            return sb.ToString();
        }

        protected override void OnClosed(EventArgs e)
        {
            StopAudio(disposeResources: true);

            base.OnClosed(e);
        }
    }
}