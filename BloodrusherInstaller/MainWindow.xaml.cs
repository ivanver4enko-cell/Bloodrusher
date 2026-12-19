using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using CmlLib.Core;
using CmlLib.Core.ModLoaders.FabricMC;

namespace BloodrusherInstaller;

public partial class MainWindow : Window
{
    private const string MinecraftVersion = "1.21.4";
    private string? _installedLauncherPath;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        SetStage(1);
        WelcomePanel.Visibility = Visibility.Visible;
        SetupPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Collapsed;
        ConfigurePanel.Visibility = Visibility.Collapsed;
        FinishPanel.Visibility = Visibility.Collapsed;
        InstallPathBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Bloodrusher");
        PopulateDrives();
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e)
    {
        SetStage(1);
        if (TermsCheck.IsChecked != true) { WelcomeError.Text = "Для продолжения примите пользовательское соглашение."; return; }
        try
        {
            if (string.IsNullOrWhiteSpace(InstallPathBox.Text))
            {
                WelcomeError.Text = "Укажите папку установки.";
                return;
            }

            var fullPath = Path.GetFullPath(InstallPathBox.Text.Trim());
            if (fullPath.Length < 4 || fullPath == Path.GetPathRoot(fullPath))
            {
                WelcomeError.Text = "Нельзя устанавливать лаунчер в корень диска. Выберите отдельную папку.";
                return;
            }

            ReviewPathText.Text = fullPath;
            DiskSpaceText.Text = GetDiskSpaceStatus(fullPath);
            WelcomeError.Text = "";
            SetupPanel.Visibility = Visibility.Collapsed;
            WelcomePanel.Visibility = Visibility.Collapsed;
            InstallButton_Click(sender, e);
        }
        catch (Exception ex)
        {
            WelcomeError.Text = "Некорректный путь установки: " + ex.Message;
        }
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetupPanel.Visibility = Visibility.Collapsed;
        WelcomePanel.Visibility = Visibility.Visible;
        SetStage(1);
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку установки Bloodrusher",
            InitialDirectory = Directory.Exists(InstallPathBox.Text)
                ? InstallPathBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            InstallPathBox.Text = dialog.FolderName;
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (TermsCheck.IsChecked != true)
        {
            SetupError.Text = "Подтвердите согласие на установку перечисленных компонентов.";
            return;
        }

        string installRoot;
        try
        {
            installRoot = Path.GetFullPath(InstallPathBox.Text.Trim());
            if (installRoot.Length < 4 || installRoot == Path.GetPathRoot(installRoot))
                throw new InvalidOperationException("Выберите отдельную папку, а не корень диска.");
        }
        catch (Exception ex)
        {
            SetupError.Text = "Некорректный путь установки: " + ex.Message;
            return;
        }

        _busy = true;
        ConfirmInstallButton.IsEnabled = false;
        SetupPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressBar.Value = 0;
        SetStage(2);

        try
        {
            // Verify every embedded payload before touching an existing installation.
            var assembly = Assembly.GetExecutingAssembly();
            foreach (var resourceName in new[]
                     {
                         "BloodrusherInstaller.BloodrusherLauncher.exe",
                         "BloodrusherInstaller.BloodrusherAuthClient.jar",
                         "BloodrusherInstaller.FabricApi.jar"
                     })
            {
                if (assembly.GetManifestResourceInfo(resourceName) is null)
                    throw new FileNotFoundException("В установщике отсутствует обязательный компонент: " + resourceName);
            }

            // Recheck immediately before writing files: free space may have changed since the review screen.
            DiskSpaceText.Text = GetDiskSpaceStatus(installRoot);
            Directory.CreateDirectory(installRoot);
            _installedLauncherPath = Path.Combine(installRoot, "BloodrusherLauncher.exe");
            var resources = Directory.CreateDirectory(Path.Combine(installRoot, "resources")).FullName;
            var gameRoot = Path.Combine(installRoot, "game");
            var installMarkerPath = Path.Combine(installRoot, "bloodrusher-install.json");
            var modPath = Path.Combine(resources, "BloodrusherAuthClient-0.2.0.jar");
            var fabricApiPath = Path.Combine(resources, "fabric-api-0.119.2+1.21.4.jar");

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            var fabricInstaller = new FabricInstaller(httpClient);
            var minecraftPath = new MinecraftPath(gameRoot);

            SetProgress("Устанавливаем Fabric Loader для Minecraft 1.21.4...", 4);
            var fabricVersionName = await fabricInstaller.Install(MinecraftVersion, minecraftPath);

            var launcher = new MinecraftLauncher(minecraftPath);
            launcher.FileProgressChanged += (_, args) => Dispatcher.BeginInvoke(() =>
            {
                double percent = args.TotalTasks > 0
                    ? (double)args.ProgressedTasks / args.TotalTasks * 88.0
                    : 0;
                SetProgress("Загружаем: " + args.Name, 7 + Math.Clamp(percent, 0, 88));
                TasksDoneText.Text = args.ProgressedTasks.ToString();
                TasksTotalText.Text = args.TotalTasks.ToString();
            });

            SetProgress("Загружаем Minecraft, библиотеки, ресурсы и Java...", 7);
            await launcher.InstallAsync(fabricVersionName);

            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigurePanel.Visibility = Visibility.Visible;
            SetStage(3);
            ConfigurePathText.Text = installRoot;
            SetConfigureProgress("Распаковка файлов лаунчера...", 20);
            await ExtractResourceAsync("BloodrusherInstaller.BloodrusherLauncher.exe", _installedLauncherPath);
            ExtractStatus.Text = "Готово"; ExtractStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(130,214,156));
            await ExtractResourceAsync("BloodrusherInstaller.BloodrusherAuthClient.jar", modPath);
            await ExtractResourceAsync("BloodrusherInstaller.FabricApi.jar", fabricApiPath);
            ModsStatus.Text = "Готово"; ModsStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(130,214,156));
            SetConfigureProgress("Установка клиентских модификаций...", 55);
            var mods = Directory.CreateDirectory(Path.Combine(gameRoot, "mods")).FullName;
            await CopyFileAtomicallyAsync(modPath, Path.Combine(mods, Path.GetFileName(modPath)));
            await CopyFileAtomicallyAsync(fabricApiPath, Path.Combine(mods, Path.GetFileName(fabricApiPath)));

            var marker = new InstallMarker
            {
                MinecraftVersion = MinecraftVersion,
                FabricVersionName = fabricVersionName
            };
            await WriteTextAtomicallyAsync(
                installMarkerPath,
                JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));

            SetConfigureProgress("Создание ярлыка...", 75);
            try
            {
                await CreateDesktopShortcutAsync(_installedLauncherPath, installRoot);
                ShortcutStatus.Text = "Готово";
                ShortcutStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(130,214,156));
            }
            catch (Exception shortcutException)
            {
                // A desktop policy or redirected Desktop folder must not invalidate the game installation.
                ShortcutStatus.Text = "Не создан";
                ShortcutStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255,128,151));
                ShortcutStatus.ToolTip = shortcutException.Message;
            }
            SetConfigureProgress("Финальная проверка...", 92);
            FinalStatus.Text = "Готово"; FinalStatus.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(130,214,156));
            SetConfigureProgress("Настройка завершена.", 100);
            ConfigurePanel.Visibility = Visibility.Collapsed;
            FinishPanel.Visibility = Visibility.Visible;
            SetStage(4);
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigurePanel.Visibility = Visibility.Collapsed;
            FinishPanel.Visibility = Visibility.Collapsed;
            WelcomePanel.Visibility = Visibility.Visible;
            WelcomeError.Text = "Не удалось завершить установку: " + ex.Message;
            SetStage(1);
        }
        finally
        {
            ConfirmInstallButton.IsEnabled = true;
            _busy = false;
        }
    }

    private void SetStage(int stage)
    {
        var circles = new[] { Stage1Circle, Stage2Circle, Stage3Circle, Stage4Circle };
        for (int i = 0; i < circles.Length; i++)
        {
            bool active = i + 1 == stage;
            bool complete = i + 1 < stage;
            circles[i].Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(active ? "#FFB51D3B" : complete ? "#FF28543C" : "#FF24212B"));
            circles[i].BorderBrush = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(active ? "#FFFF8197" : complete ? "#FF68B987" : "#FF765061"));
            if (circles[i].Child is System.Windows.Controls.TextBlock label)
                label.Text = complete ? "✓" : (i + 1).ToString();
        }
    }

    private void PopulateDrives()
    {
        DriveBox.Items.Clear();
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
            DriveBox.Items.Add(drive.Name + " (" + drive.DriveType + ")");
        var root = Path.GetPathRoot(InstallPathBox.Text);
        var selected = DriveBox.Items.Cast<string>().FirstOrDefault(x => x.StartsWith(root ?? "?", StringComparison.OrdinalIgnoreCase));
        if (selected is not null) DriveBox.SelectedItem = selected;
        else if (DriveBox.Items.Count > 0) DriveBox.SelectedIndex = 0;
        UpdateDriveSpace();
    }

    private void DriveBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || DriveBox.SelectedItem is not string selected) return;
        var root = selected[..3];
        var folder = Path.Combine(root, "Games", "Bloodrusher");
        InstallPathBox.Text = folder;
        UpdateDriveSpace();
    }

    private void UpdateDriveSpace()
    {
        try { var root = Path.GetPathRoot(Path.GetFullPath(InstallPathBox.Text)); var d = new DriveInfo(root!); DriveSpaceText.Text = $"{d.AvailableFreeSpace / 1024d / 1024d / 1024d:F1} ГБ"; }
        catch { DriveSpaceText.Text = "Недоступно"; }
    }

    private void SetConfigureProgress(string text, double percent)
    {
        ProgressStatus.Text = text;
        ConfigureBar.Value = Math.Clamp(percent, 0, 100);
        ConfigurePercentText.Text = $"{ConfigureBar.Value:0}%";
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private static string GetDiskSpaceStatus(string installPath)
    {
        const long minimumFreeBytes = 4L * 1024 * 1024 * 1024;
        var root = Path.GetPathRoot(Path.GetFullPath(installPath));
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("Не удалось определить диск для установки.");

        var drive = new DriveInfo(root);
        if (!drive.IsReady)
            throw new IOException($"Диск {root} недоступен.");

        var freeBytes = drive.AvailableFreeSpace;
        var freeGiB = freeBytes / 1024d / 1024d / 1024d;
        if (freeBytes < minimumFreeBytes)
            throw new IOException($"На диске {root} свободно только {freeGiB:F1} ГБ. Для установки требуется не менее 4 ГБ свободного места.");

        return $"Свободно на диске: {freeGiB:F1} ГБ — достаточно для установки.";
    }

    private void SetProgress(string text, double percent)
    {
        ProgressStatus.Text = text;
        ProgressBar.Value = Math.Clamp(percent, 0, 100);
        DownloadPercentText.Text = $"{ProgressBar.Value:0}%";
    }

    private static async Task ExtractResourceAsync(string resourceName, string outputPath)
    {
        await using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException("В установщике отсутствует ресурс: " + resourceName);
        var temporaryPath = outputPath + ".bloodrusher-tmp";
        try
        {
            await using (var destination = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, useAsync: true))
            {
                await source.CopyToAsync(destination);
                await destination.FlushAsync();
            }
            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task CopyFileAtomicallyAsync(string sourcePath, string destinationPath)
    {
        var temporaryPath = destinationPath + ".bloodrusher-tmp";
        try
        {
            await using (var source = File.OpenRead(sourcePath))
            await using (var destination = new FileStream(
                temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await source.CopyToAsync(destination);
                await destination.FlushAsync();
            }
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task WriteTextAtomicallyAsync(string destinationPath, string content)
    {
        var temporaryPath = destinationPath + ".bloodrusher-tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, content);
            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task CreateDesktopShortcutAsync(string targetPath, string workingDirectory)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var shortcutPath = Path.Combine(desktop, "Bloodrusher Launcher.lnk");
        string qTarget = targetPath.Replace("'", "''");
        string qShortcut = shortcutPath.Replace("'", "''");
        string qWorking = workingDirectory.Replace("'", "''");
        string script = "$s=(New-Object -ComObject WScript.Shell).CreateShortcut('" + qShortcut +
                        "');$s.TargetPath='" + qTarget + "';$s.WorkingDirectory='" + qWorking + "';$s.Save()";
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script },
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось создать ярлык.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Windows не смог создать ярлык на рабочем столе.");
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (LaunchAfterInstallCheck.IsChecked == true)
            {
                if (string.IsNullOrWhiteSpace(_installedLauncherPath) || !File.Exists(_installedLauncherPath))
                    throw new FileNotFoundException("Файл BloodrusherLauncher.exe не найден в папке установки.");

                var startInfo = new ProcessStartInfo
                {
                    FileName = _installedLauncherPath,
                    WorkingDirectory = Path.GetDirectoryName(_installedLauncherPath)!,
                    UseShellExecute = true
                };
                var process = Process.Start(startInfo);
                if (process is null)
                    throw new InvalidOperationException("Windows не смог запустить Bloodrusher Launcher.");
            }

            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Не удалось запустить Bloodrusher Launcher.\n\n" + ex.Message +
                "\n\nОткройте папку установки и проверьте наличие BloodrusherLauncher.exe.",
                "Ошибка запуска Bloodrusher",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private sealed class InstallMarker
    {
        public string MinecraftVersion { get; set; } = "";
        public string FabricVersionName { get; set; } = "";
    }
}
