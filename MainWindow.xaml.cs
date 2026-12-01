using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace PhotoCompressorWinUI
{
    public sealed class FileQueueItem : INotifyPropertyChanged
    {
        private string _outSizeText = "—";
        private string _savingsText = "";
        private string _dimsText = "";
        private string _statusText = "Ожидает";
        private Brush _statusBrush = new SolidColorBrush(Colors.Gray);

        public string FilePath { get; set; }
        public string OutputPath { get; set; }
        public string FileName { get; set; }
        public long OrigBytes { get; set; }
        public string OrigSizeText { get; set; }
        public ImageSource Thumbnail { get; set; }

        public string OutSizeText
        {
            get => _outSizeText;
            set { _outSizeText = value; OnPropertyChanged(nameof(OutSizeText)); }
        }

        public string SavingsText
        {
            get => _savingsText;
            set { _savingsText = value; OnPropertyChanged(nameof(SavingsText)); }
        }

        public string DimsText
        {
            get => _dimsText;
            set { _dimsText = value; OnPropertyChanged(nameof(DimsText)); }
        }

        public string StatusText
        {
            get => _statusText;
            set { _statusText = value; OnPropertyChanged(nameof(StatusText)); }
        }

        public Brush StatusBrush
        {
            get => _statusBrush;
            set { _statusBrush = value; OnPropertyChanged(nameof(StatusBrush)); }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed partial class MainWindow : Window
    {
        private readonly ObservableCollection<FileQueueItem> _items = new ObservableCollection<FileQueueItem>();
        private readonly CompressionSettings _settings;
        private bool _isInitializing = true;
        private bool _isRunning;
        private bool _isDialogOpen;
        private bool _isCheckingUpdates;
        private bool _isDownloadingUpdate;
        private UpdateReleaseInfo _latestRelease;
        private CancellationTokenSource _cts;
        private string _lastOutputDir;

        public MainWindow()
        {
            _settings = CompressionSettings.Load();
            InitializeComponent();
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            SetWindowIcon();
            ApplyLoadedSettings();
            ApplyTheme();
            InitUpdaterInfo();
            _isInitializing = false;

            QueueListView.ItemsSource = _items;
            Closed += (s, e) => _settings.Save();

            if (_settings.CheckUpdatesOnStartup && GitHubUpdater.IsValidRepoSlug(_settings.GitHubRepo))
            {
                _ = CheckUpdatesAsync(silent: true);
            }
        }

        private void InitUpdaterInfo()
        {
            TxtAppSubtitle.Text = $"v{GitHubUpdater.CurrentVersionText}";
            TxtCurrentVersion.Text = $"Photo Compressor · Версия {GitHubUpdater.CurrentVersionText}";
            TxtInstallMode.Text = GitHubUpdater.IsPortableMode
                ? "Режим запуска: Portable (обновление через .zip)"
                : "Режим запуска: Установленная версия (обновление через Setup.exe)";
        }

        private void SetWindowIcon()
        {
            try
            {
                string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
                if (File.Exists(iconPath))
                {
                    AppWindow.SetIcon(iconPath);
                }
            }
            catch { }
        }

        private void ApplyTheme()
        {
            switch (_settings.ThemeMode)
            {
                case 1:
                    RootGrid.RequestedTheme = ElementTheme.Light;
                    IconTheme.Glyph = "\uE706";
                    TxtThemeLabel.Text = "Тема: Светлая";
                    break;
                case 2:
                    RootGrid.RequestedTheme = ElementTheme.Dark;
                    IconTheme.Glyph = "\uE708";
                    TxtThemeLabel.Text = "Тема: Тёмная";
                    break;
                default:
                    RootGrid.RequestedTheme = ElementTheme.Default;
                    IconTheme.Glyph = "\uE793";
                    TxtThemeLabel.Text = "Тема: Авто";
                    break;
            }
        }

        private void BtnTheme_Click(object sender, RoutedEventArgs e)
        {
            _settings.ThemeMode = (_settings.ThemeMode + 1) % 3;
            ApplyTheme();
            _settings.Save();
        }

        private void MainNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (CompressionView == null || UpdatesView == null) return;
            if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            {
                bool showUpdates = tag == "updates";
                CompressionView.Visibility = showUpdates ? Visibility.Collapsed : Visibility.Visible;
                UpdatesView.Visibility = showUpdates ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void ApplyLoadedSettings()
        {
            NumTargetKb.Value = Math.Max(20, Math.Min(51200, _settings.TargetKb));

            RbFormat.SelectedIndex = _settings.Format switch
            {
                OutputFormat.WebP => 1,
                OutputFormat.KeepOriginal => 2,
                _ => 0
            };

            SlMinQ.Value = Math.Max(20, Math.Min(90, _settings.MinQuality));
            SlMaxQ.Value = Math.Max((int)SlMinQ.Value, Math.Min(98, _settings.MaxQuality));
            _settings.MinQuality = (int)SlMinQ.Value;
            _settings.MaxQuality = (int)SlMaxQ.Value;
            LblMinQ.Text = $"{(int)SlMinQ.Value}%";
            LblMaxQ.Text = $"{(int)SlMaxQ.Value}%";

            CbMaxDim.SelectedIndex = _settings.MaxDimension switch
            {
                null => 0,
                3840 => 1,
                2560 => 2,
                1920 => 3,
                1280 => 4,
                _ => 2
            };

            TsAutoDownscale.IsOn = _settings.AutoDownscale;
            TsStripMeta.IsOn = _settings.StripMetadata;
            TsSubfolders.IsOn = _settings.IncludeSubfolders;
            TsOverwrite.IsOn = _settings.Overwrite;
            TxtSuffix.Text = _settings.Suffix ?? "_compressed";
            TxtGitHubRepo.Text = _settings.GitHubRepo ?? "XZ-LITE/PhotoCompressor";
            TsCheckStartup.IsOn = _settings.CheckUpdatesOnStartup;

            if (!string.IsNullOrEmpty(_settings.OutputDir) && Directory.Exists(_settings.OutputDir))
            {
                RbOutput.SelectedIndex = 1;
                CustomOutPanel.Visibility = Visibility.Visible;
                LblOutDir.Text = _settings.OutputDir;
            }
            else
            {
                _settings.OutputDir = null;
                RbOutput.SelectedIndex = 0;
                CustomOutPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void PresetBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && long.TryParse(btn.Tag?.ToString(), out long kb))
            {
                NumTargetKb.Value = kb;
                _settings.TargetKb = kb;
                _settings.Save();
            }
        }

        private void NumTargetKb_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_isInitializing) return;
            if (!double.IsNaN(args.NewValue) && args.NewValue >= 20)
            {
                _settings.TargetKb = (long)args.NewValue;
                _settings.Save();
            }
        }

        private void RbFormat_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || RbFormat == null) return;
            _settings.Format = RbFormat.SelectedIndex switch
            {
                1 => OutputFormat.WebP,
                2 => OutputFormat.KeepOriginal,
                _ => OutputFormat.Jpeg
            };
            _settings.Save();
        }

        private void SlMinQ_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (LblMinQ == null || SlMaxQ == null) return;
            int v = (int)e.NewValue;
            LblMinQ.Text = $"{v}%";
            if (_isInitializing) return;
            _settings.MinQuality = v;
            if (SlMaxQ.Value < v) SlMaxQ.Value = v;
            _settings.Save();
        }

        private void SlMaxQ_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (LblMaxQ == null || SlMinQ == null) return;
            int v = (int)e.NewValue;
            if (v < SlMinQ.Value)
            {
                SlMaxQ.Value = SlMinQ.Value;
                return;
            }
            LblMaxQ.Text = $"{v}%";
            if (_isInitializing) return;
            _settings.MaxQuality = v;
            _settings.Save();
        }

        private void CbMaxDim_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || CbMaxDim == null) return;
            int?[] dims = { null, 3840, 2560, 1920, 1280 };
            if (CbMaxDim.SelectedIndex >= 0 && CbMaxDim.SelectedIndex < dims.Length)
            {
                _settings.MaxDimension = dims[CbMaxDim.SelectedIndex];
                _settings.Save();
            }
        }

        private void TsAutoDownscale_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || TsAutoDownscale == null) return;
            _settings.AutoDownscale = TsAutoDownscale.IsOn;
            _settings.Save();
        }

        private void TsStripMeta_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || TsStripMeta == null) return;
            _settings.StripMetadata = TsStripMeta.IsOn;
            _settings.Save();
        }

        private void TsSubfolders_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || TsSubfolders == null) return;
            _settings.IncludeSubfolders = TsSubfolders.IsOn;
            _settings.Save();
        }

        private void TxtSuffix_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializing || TxtSuffix == null) return;
            _settings.Suffix = TxtSuffix.Text.Trim();
            _settings.Save();
        }

        private void TsOverwrite_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || TsOverwrite == null) return;
            _settings.Overwrite = TsOverwrite.IsOn;
            _settings.Save();
        }

        private void TxtGitHubRepo_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializing || TxtGitHubRepo == null) return;
            _settings.GitHubRepo = TxtGitHubRepo.Text.Trim();
            _settings.Save();
        }

        private void TsCheckStartup_Toggled(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || TsCheckStartup == null) return;
            _settings.CheckUpdatesOnStartup = TsCheckStartup.IsOn;
            _settings.Save();
        }

        private async void RbOutput_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || RbOutput == null || CustomOutPanel == null) return;
            if (RbOutput.SelectedIndex == 0)
            {
                _settings.OutputDir = null;
                CustomOutPanel.Visibility = Visibility.Collapsed;
                _settings.Save();
            }
            else
            {
                CustomOutPanel.Visibility = Visibility.Visible;
                if (string.IsNullOrEmpty(_settings.OutputDir))
                {
                    await PickOutputFolderAsync();
                }
            }
        }

        private async void BtnPickOutDir_Click(object sender, RoutedEventArgs e)
        {
            await PickOutputFolderAsync();
        }

        private async Task PickOutputFolderAsync()
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            StorageFolder folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                _settings.OutputDir = folder.Path;
                LblOutDir.Text = folder.Path;
                _settings.Save();
            }
            else if (string.IsNullOrEmpty(_settings.OutputDir))
            {
                RbOutput.SelectedIndex = 0;
            }
        }

        // --- Updates Logic ---

        private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
        {
            await CheckUpdatesAsync(silent: false);
        }

        private async Task CheckUpdatesAsync(bool silent)
        {
            if (_isCheckingUpdates || _isDownloadingUpdate) return;

            _isCheckingUpdates = true;
            if (!silent)
            {
                BtnCheckUpdates.IsEnabled = false;
                UpdateCheckRing.IsActive = true;
                UpdateCheckRing.Visibility = Visibility.Visible;
                UpdateInfoBar.IsOpen = false;
                UpdateReleaseCard.Visibility = Visibility.Collapsed;
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var release = await GitHubUpdater.CheckLatestReleaseAsync(_settings.GitHubRepo, cts.Token);
                _latestRelease = release;

                if (release.IsNewer)
                {
                    UpdateBadge.Visibility = Visibility.Visible;
                    UpdateInfoBar.Severity = InfoBarSeverity.Informational;
                    UpdateInfoBar.Title = $"Доступна новая версия: {release.TagName}";
                    UpdateInfoBar.Message = $"Текущая версия: {GitHubUpdater.CurrentVersionText}. Нажмите «Скачать и обновить», чтобы установить обновление.";
                    UpdateInfoBar.IsOpen = true;

                    TxtReleaseTitle.Text = $"{release.ReleaseName} ({release.TagName})";
                    TxtReleaseNotes.Text = release.ReleaseNotes;

                    if (!string.IsNullOrEmpty(release.AssetDownloadUrl))
                    {
                        TxtAssetInfo.Text = $"Файл: {release.AssetName} · {FormatBytes(release.AssetSizeBytes)}";
                        BtnDownloadUpdate.IsEnabled = true;
                    }
                    else
                    {
                        TxtAssetInfo.Text = "Готовый файл не прикреплён к релизу — можно скачать вручную на GitHub.";
                        BtnDownloadUpdate.IsEnabled = false;
                    }
                    UpdateReleaseCard.Visibility = Visibility.Visible;
                }
                else
                {
                    UpdateBadge.Visibility = Visibility.Collapsed;
                    if (!silent)
                    {
                        UpdateInfoBar.Severity = InfoBarSeverity.Success;
                        UpdateInfoBar.Title = "У вас установлена актуальная версия";
                        UpdateInfoBar.Message = $"Последний релиз на GitHub: {release.TagName} (текущая: {GitHubUpdater.CurrentVersionText}).";
                        UpdateInfoBar.IsOpen = true;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    UpdateInfoBar.Severity = InfoBarSeverity.Error;
                    UpdateInfoBar.Title = "Не удалось проверить обновления";
                    UpdateInfoBar.Message = ex.Message;
                    UpdateInfoBar.IsOpen = true;
                }
            }
            finally
            {
                _isCheckingUpdates = false;
                BtnCheckUpdates.IsEnabled = true;
                UpdateCheckRing.IsActive = false;
                UpdateCheckRing.Visibility = Visibility.Collapsed;
            }
        }

        private async void BtnDownloadUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_isDownloadingUpdate || _latestRelease == null || string.IsNullOrEmpty(_latestRelease.AssetDownloadUrl))
                return;

            _isDownloadingUpdate = true;
            BtnDownloadUpdate.IsEnabled = false;
            BtnCheckUpdates.IsEnabled = false;
            TxtGitHubRepo.IsEnabled = false;
            UpdateDownloadPanel.Visibility = Visibility.Visible;
            UpdateDownloadProgress.Value = 0;
            TxtDownloadPercent.Text = "0%";

            var progress = new Progress<double>(pct =>
            {
                UpdateDownloadProgress.Value = pct;
                TxtDownloadPercent.Text = $"{pct:F0}%";
            });

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                await GitHubUpdater.DownloadAndApplyUpdateAsync(_latestRelease, progress, cts.Token);
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                UpdateInfoBar.Severity = InfoBarSeverity.Error;
                UpdateInfoBar.Title = "Ошибка при скачивании или установке обновления";
                UpdateInfoBar.Message = ex.Message;
                UpdateInfoBar.IsOpen = true;

                _isDownloadingUpdate = false;
                BtnDownloadUpdate.IsEnabled = true;
                BtnCheckUpdates.IsEnabled = true;
                TxtGitHubRepo.IsEnabled = true;
                UpdateDownloadPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnOpenGitHubRelease_Click(object sender, RoutedEventArgs e)
        {
            string url = _latestRelease?.HtmlUrl;
            if (!string.IsNullOrEmpty(url))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
        }

        // --- Queue & Compression Logic ---

        private async void BtnAddFiles_Click(object sender, RoutedEventArgs e)
        {
            await AddFilesInteractiveAsync();
        }

        private async Task AddFilesInteractiveAsync()
        {
            if (_isRunning) return;
            var picker = new FileOpenPicker();
            foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif" })
            {
                picker.FileTypeFilter.Add(ext);
            }
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
            {
                int before = _items.Count;
                foreach (var f in files) AddSingleFile(f.Path);
                LblStatus.Text = $"Добавлено файлов: {_items.Count - before}";
                UpdateUiState();
            }
        }

        private async void BtnAddFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            StorageFolder folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                int before = _items.Count;
                AddPath(folder.Path);
                LblStatus.Text = $"Добавлено файлов: {_items.Count - before}";
                UpdateUiState();
            }
        }

        private void AccelOpenFiles_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (CompressionView.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                _ = AddFilesInteractiveAsync();
            }
        }

        private void AccelPaste_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (CompressionView.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                _ = PasteFromClipboardAsync();
            }
        }

        private void AccelCancel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (_isRunning)
            {
                args.Handled = true;
                BtnCancel_Click(this, new RoutedEventArgs());
            }
        }

        private async Task PasteFromClipboardAsync()
        {
            if (_isRunning) return;
            try
            {
                var content = Clipboard.GetContent();
                if (content.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await content.GetStorageItemsAsync();
                    int before = _items.Count;
                    foreach (var item in items) AddPath(item.Path);
                    int added = _items.Count - before;
                    if (added > 0) LblStatus.Text = $"Вставлено из буфера: {added}";
                    UpdateUiState();
                }
            }
            catch { }
        }

        private void Queue_DragEnter(object sender, DragEventArgs e)
        {
            if (!_isRunning && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out object brushObj) && brushObj is Brush accentBrush)
                {
                    DropZone.BorderBrush = accentBrush;
                    QueueListView.BorderBrush = accentBrush;
                }
                DropZoneContent.Scale = new System.Numerics.Vector3(1.05f, 1.05f, 1.0f);
            }
        }

        private void Queue_DragLeave(object sender, DragEventArgs e)
        {
            RestoreQueueBorders();
        }

        private void RestoreQueueBorders()
        {
            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out object brushObj) && brushObj is Brush normalBrush)
            {
                DropZone.BorderBrush = normalBrush;
                QueueListView.BorderBrush = normalBrush;
            }
            DropZoneContent.Scale = new System.Numerics.Vector3(1.0f, 1.0f, 1.0f);
        }

        private void Queue_DragOver(object sender, DragEventArgs e)
        {
            if (!_isRunning && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
            }
        }

        private async void Queue_Drop(object sender, DragEventArgs e)
        {
            RestoreQueueBorders();
            if (_isRunning || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var items = await e.DataView.GetStorageItemsAsync();
            int before = _items.Count;
            foreach (var item in items)
            {
                AddPath(item.Path);
            }
            int added = _items.Count - before;
            if (added > 0) LblStatus.Text = $"Добавлено файлов: {added}";
            UpdateUiState();
        }

        private void AddPath(string path)
        {
            if (Directory.Exists(path))
            {
                AddDirectorySafe(path, _settings.IncludeSubfolders);
            }
            else if (File.Exists(path) && ImageCompressor.IsSupportedImage(path))
            {
                AddSingleFile(path);
            }
        }

        private void AddDirectorySafe(string dir, bool recursive)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (ImageCompressor.IsSupportedImage(file)) AddSingleFile(file);
                }

                if (!recursive) return;

                foreach (string subDir in Directory.EnumerateDirectories(dir))
                {
                    AddDirectorySafe(subDir, true);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        private void AddSingleFile(string path)
        {
            foreach (var existing in _items)
            {
                if (string.Equals(existing.FilePath, path, StringComparison.OrdinalIgnoreCase)) return;
            }

            long bytes = new FileInfo(path).Length;
            BitmapImage thumb = null;
            try
            {
                thumb = new BitmapImage(new Uri(path, UriKind.Absolute))
                {
                    DecodePixelWidth = 96,
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache
                };
            }
            catch { }

            _items.Add(new FileQueueItem
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                OrigBytes = bytes,
                OrigSizeText = FormatBytes(bytes),
                Thumbnail = thumb
            });
        }

        private async void QueueListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (_isRunning || _isDialogOpen) return;
            if (e.ClickedItem is not FileQueueItem item) return;
            if (string.IsNullOrEmpty(item.OutputPath) || !File.Exists(item.OutputPath)) return;

            _isDialogOpen = true;
            try
            {
                var grid = new Grid { ColumnSpacing = 14, RowSpacing = 8 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var lblBefore = new TextBlock { Text = $"До ({item.OrigSizeText})", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                var lblAfter = new TextBlock { Text = $"После ({item.OutSizeText} {item.SavingsText})", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                Grid.SetColumn(lblBefore, 0);
                Grid.SetColumn(lblAfter, 1);

                var imgBefore = new Image
                {
                    MaxHeight = 280,
                    Stretch = Stretch.Uniform,
                    Source = new BitmapImage(new Uri(item.FilePath, UriKind.Absolute)) { DecodePixelWidth = 600, CreateOptions = BitmapCreateOptions.IgnoreImageCache }
                };
                var imgAfter = new Image
                {
                    MaxHeight = 280,
                    Stretch = Stretch.Uniform,
                    Source = new BitmapImage(new Uri(item.OutputPath, UriKind.Absolute)) { DecodePixelWidth = 600, CreateOptions = BitmapCreateOptions.IgnoreImageCache }
                };
                Grid.SetRow(imgBefore, 1); Grid.SetColumn(imgBefore, 0);
                Grid.SetRow(imgAfter, 1); Grid.SetColumn(imgAfter, 1);

                var lblInfo = new TextBlock
                {
                    Text = $"{item.DimsText} · {item.StatusText}\n{item.OutputPath}",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.8
                };
                Grid.SetRow(lblInfo, 2);
                Grid.SetColumnSpan(lblInfo, 2);

                grid.Children.Add(lblBefore);
                grid.Children.Add(lblAfter);
                grid.Children.Add(imgBefore);
                grid.Children.Add(imgAfter);
                grid.Children.Add(lblInfo);

                var dlg = new ContentDialog
                {
                    Title = item.FileName,
                    Content = grid,
                    PrimaryButtonText = "Показать в папке",
                    CloseButtonText = "Закрыть",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot
                };

                if (await dlg.ShowAsync() == ContentDialogResult.Primary)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.OutputPath}\"") { UseShellExecute = true });
                }
            }
            finally
            {
                _isDialogOpen = false;
            }
        }

        private void BtnRemoveItem_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning) return;
            if (sender is Button btn && btn.Tag is string path)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i].FilePath == path)
                    {
                        _items.RemoveAt(i);
                        break;
                    }
                }
                UpdateUiState();
            }
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            _items.Clear();
            _lastOutputDir = null;
            LblSummary.Text = "";
            StatusInfoBar.IsOpen = false;
            BtnOpenOutDir.Visibility = Visibility.Collapsed;
            LblStatus.Text = "Список очищен.";
            UpdateUiState();
        }

        private void BtnOpenOutDir_Click(object sender, RoutedEventArgs e)
        {
            string dir = !string.IsNullOrEmpty(_settings.OutputDir) ? _settings.OutputDir : _lastOutputDir;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning && _cts != null)
            {
                BtnCancel.IsEnabled = false;
                LblStatus.Text = "Отмена сжатия...";
                _cts.Cancel();
            }
        }

        private async void BtnCompress_Click(object sender, RoutedEventArgs e)
        {
            if (_isRunning || _items.Count == 0) return;

            _isRunning = true;
            _cts = new CancellationTokenSource();
            _lastOutputDir = null;
            LblSummary.Text = "";
            StatusInfoBar.IsOpen = false;
            BtnOpenOutDir.Visibility = Visibility.Collapsed;
            ProgressBar.Minimum = 0;
            ProgressBar.Maximum = _items.Count;
            ProgressBar.Value = 0;
            ProgressBar.Visibility = Visibility.Visible;
            BtnCancel.Visibility = Visibility.Visible;
            BtnCancel.IsEnabled = true;
            LblStatus.Text = $"Параллельное сжатие ({_items.Count} шт.)...";

            var workItems = _items.ToList();
            foreach (var it in workItems)
            {
                it.OutputPath = null;
                it.OutSizeText = "—";
                it.SavingsText = "";
                it.DimsText = "";
                it.StatusText = "Ожидает";
                it.StatusBrush = new SolidColorBrush(Colors.Gray);
            }
            UpdateUiState();

            var settingsCopy = _settings.Clone();
            long totalOrig = 0;
            long totalOut = 0;
            int okCount = 0;
            int errCount = 0;
            int overLimitCount = 0;
            int doneCount = 0;
            bool wasCancelled = false;

            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1),
                CancellationToken = _cts.Token
            };

            try
            {
                await Parallel.ForEachAsync(workItems, parallelOpts, async (item, ct) =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        item.StatusText = "Сжатие...";
                        item.StatusBrush = new SolidColorBrush(Color.FromArgb(255, 96, 165, 250));
                    });

                    try
                    {
                        var res = await Task.Run(() => ImageCompressor.CompressImage(item.FilePath, settingsCopy, ct), ct);
                        Interlocked.Add(ref totalOrig, res.OrigBytes);
                        Interlocked.Add(ref totalOut, res.OutBytes);
                        Interlocked.Increment(ref okCount);
                        if (!res.HitTarget) Interlocked.Increment(ref overLimitCount);

                        if (_lastOutputDir == null)
                        {
                            Interlocked.CompareExchange(ref _lastOutputDir, Path.GetDirectoryName(res.OutputPath), null);
                        }

                        double savedPct = res.OrigBytes > 0 ? 100.0 * (1.0 - ((double)res.OutBytes / res.OrigBytes)) : 0.0;
                        string qLabel = res.UsedQuality.HasValue ? $"{res.CodecName} Q={res.UsedQuality.Value}" : res.CodecName;

                        DispatcherQueue.TryEnqueue(() =>
                        {
                            item.OutputPath = res.OutputPath;
                            item.OutSizeText = FormatBytes(res.OutBytes);
                            item.SavingsText = $"(-{savedPct:F0}%)";
                            item.DimsText = res.OrigDims != res.OutDims
                                ? $"{res.OrigDims.Width}×{res.OrigDims.Height} → {res.OutDims.Width}×{res.OutDims.Height}"
                                : $"{res.OutDims.Width}×{res.OutDims.Height}";

                            if (res.HitTarget)
                            {
                                item.StatusText = $"Готово · {qLabel}";
                                item.StatusBrush = new SolidColorBrush(Color.FromArgb(255, 74, 222, 128));
                            }
                            else
                            {
                                item.StatusText = $"Лимит · {qLabel}";
                                item.StatusBrush = new SolidColorBrush(Color.FromArgb(255, 251, 191, 36));
                            }
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            item.StatusText = "Отменено";
                            item.StatusBrush = new SolidColorBrush(Colors.Gray);
                        });
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref errCount);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            item.StatusText = "Ошибка";
                            item.DimsText = ex.Message;
                            item.StatusBrush = new SolidColorBrush(Color.FromArgb(255, 248, 113, 113));
                        });
                    }
                    finally
                    {
                        int cur = Interlocked.Increment(ref doneCount);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            ProgressBar.Value = cur;
                        });
                    }
                });
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                _isRunning = false;
                ProgressBar.Visibility = Visibility.Collapsed;
                BtnCancel.Visibility = Visibility.Collapsed;

                if (totalOrig > 0 && totalOut > 0)
                {
                    double totalSaved = 100.0 * (1.0 - ((double)totalOut / totalOrig));
                    LblSummary.Text = $"{FormatBytes(totalOrig)} → {FormatBytes(totalOut)} (-{totalSaved:F1}%)";
                }

                if (wasCancelled)
                {
                    LblStatus.Text = $"Отменено пользователем. Успешно сжато: {okCount}";
                }
                else
                {
                    LblStatus.Text = errCount == 0
                        ? $"Готово! Нажмите на карточку для сравнения «До / После»."
                        : $"Завершено: успешно {okCount}, ошибок {errCount}";
                }

                if (errCount > 0)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Error;
                    StatusInfoBar.Title = "Часть файлов не удалось обработать";
                    StatusInfoBar.Message = $"Ошибок: {errCount}. Проверьте, что файлы не повреждены и не заблокированы.";
                    StatusInfoBar.IsOpen = true;
                }
                else if (overLimitCount > 0)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Title = $"Не все фото уложились в лимит ({overLimitCount} шт.)";
                    StatusInfoBar.Message = "Попробуйте выбрать формат WebP, снизить мин. качество или включить авто-уменьшение разрешения.";
                    StatusInfoBar.IsOpen = true;
                }

                BtnOpenOutDir.Visibility = okCount > 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateUiState();
            }
        }

        private void UpdateUiState()
        {
            bool hasItems = _items.Count > 0;
            DropZone.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
            QueueListView.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;

            SettingsPanel.IsHitTestVisible = !_isRunning;
            SettingsPanel.Opacity = _isRunning ? 0.6 : 1.0;
            BtnAddFiles.IsEnabled = !_isRunning;
            BtnAddFolder.IsEnabled = !_isRunning;
            BtnClear.IsEnabled = !_isRunning && hasItems;
            BtnCompress.IsEnabled = !_isRunning && hasItems;
            TxtCompressBtn.Text = $"Сжать ({_items.Count})";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0):F2} МБ";
            if (bytes >= 1024L)
                return $"{bytes / 1024.0:F0} КБ";
            return $"{bytes} Б";
        }
    }
}
