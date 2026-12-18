using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;

namespace BloodrusherLauncher;

public partial class MainWindow : Window
{
    private const string MinecraftVersion = "1.21.4";
    private const string ServerAddress = "bloodrusher.goida.host";
    private const int ServerPort = 25565;

    private string _gameDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ".bloodrusher", "game");
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bloodrusher", "launcher-settings.json");

    private string? _installedFabricVersion;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        NicknameBox.Text = Environment.UserName.Length is >= 3 and <= 16
            && Regex.IsMatch(Environment.UserName, "^[A-Za-z0-9_]+$")
            ? Environment.UserName
            : "Player";

        LoadSettings();
        GameDirectoryBox.Text = _gameDirectory;
        RefreshInstallState();
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath))
                return;

            var settings = JsonSerializer.Deserialize<LauncherSettings>(
                File.ReadAllText(_settingsPath));

            if (!string.IsNullOrWhiteSpace(settings?.GameDirectory))
                _gameDirectory = Path.GetFullPath(settings.GameDirectory);
        }
        catch
        {
            // A damaged settings file should not prevent the launcher from opening.
        }
    }

    private void SaveSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(
            new LauncherSettings { GameDirectory = _gameDirectory },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private string GetInstallMarkerPath() =>
        Path.Combine(_gameDirectory, "bloodrusher-install.json");

    private void RefreshInstallState()
    {
        _installedFabricVersion = null;

        try
        {
            if (File.Exists(GetInstallMarkerPath()))
            {
                var marker = JsonSerializer.Deserialize<InstallMarker>(
                    File.ReadAllText(GetInstallMarkerPath()));

                if (marker?.MinecraftVersion == MinecraftVersion
                    && !string.IsNullOrWhiteSpace(marker.FabricVersionName))
                {
                    var versionJson = Path.Combine(
                        _gameDirectory, "versions", marker.FabricVersionName,
                        marker.FabricVersionName + ".json");

                    if (File.Exists(versionJson))
                        _installedFabricVersion = marker.FabricVersionName;
                }
            }
        }
        catch
        {
            _installedFabricVersion = null;
        }

        if (_installedFabricVersion is not null)
        {
            MainTitle.Text = "ИГРА УСТАНОВЛЕНА";
            DescriptionText.Text = "Всё готово. Нажмите кнопку ниже — Minecraft запустится и подключится к серверу BloodRusher.";
            InstallButton.Visibility = Visibility.Collapsed;
            PlayButton.Visibility = Visibility.Visible;
            StatusText.Text = "Установка завершена. Сервер: " + ServerAddress;
            InstallProgress.Value = 100;
        }
        else
        {
            MainTitle.Text = "ПОДГОТОВКА К ИГРЕ";
            DescriptionText.Text = "Выберите папку, в которую установить Minecraft.";
            InstallButton.Visibility = Visibility.Visible;
            PlayButton.Visibility = Visibility.Collapsed;
            StatusText.Text = "Нажмите «Установить Minecraft». Это потребуется только при первой установке.";
            InstallProgress.Value = 0;
        }
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var initialDirectory = Directory.Exists(_gameDirectory)
            ? _gameDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку для установки Bloodrusher",
            InitialDirectory = initialDirectory,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
            return;

        _gameDirectory = Path.GetFullPath(dialog.FolderName);
        GameDirectoryBox.Text = _gameDirectory;

        try
        {
            SaveSettings();
            RefreshInstallState();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Не удалось сохранить настройки папки:\n{ex.Message}",
                "Bloodrusher Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private MinecraftLauncher CreateLauncher()
    {
        var launcher = new MinecraftLauncher(new MinecraftPath(_gameDirectory));

        launcher.FileProgressChanged += (_, args) =>
        {
            Dispatcher.Invoke(() =>
            {
                var percent = args.TotalTasks > 0
                    ? (double)args.ProgressedTasks / args.TotalTasks * 100
                    : 0;

                SetStatus($"Загрузка: {args.Name}", Math.Clamp(percent, 0, 100));
            });
        };

        return launcher;
    }

    private async void InstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        SetBusy(true);
        InstallProgress.Value = 0;

        try
        {
            Directory.CreateDirectory(_gameDirectory);
            SaveSettings();

            var minecraftPath = new MinecraftPath(_gameDirectory);
            var launcher = CreateLauncher();

            using var httpClient = new HttpClient();
            var fabricInstaller = new FabricInstaller(httpClient);

            SetStatus("Установка Fabric для Minecraft 1.21.4…", 3);
            var fabricVersionName = await fabricInstaller.Install(
                MinecraftVersion, minecraftPath);

            SetStatus("Загрузка Minecraft, библиотек, ресурсов и Java…", 8);
            await launcher.InstallAsync(fabricVersionName);

            var marker = new InstallMarker
            {
                MinecraftVersion = MinecraftVersion,
                FabricVersionName = fabricVersionName
            };
            File.WriteAllText(
                GetInstallMarkerPath(),
                JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));

            _installedFabricVersion = fabricVersionName;
            SetStatus("Установка завершена. Теперь можно играть!", 100);
            RefreshInstallState();
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось установить игру.", 0);
            MessageBox.Show(
                $"Ошибка установки:\n\n{ex.Message}\n\nПапка игры: {_gameDirectory}",
                "Bloodrusher Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var nickname = NicknameBox.Text.Trim();
        if (!Regex.IsMatch(nickname, "^[A-Za-z0-9_]{3,16}$"))
        {
            MessageBox.Show(
                "Ник должен содержать 3–16 символов: латинские буквы, цифры или подчёркивание.",
                "Некорректный ник", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(_installedFabricVersion))
        {
            RefreshInstallState();
            if (string.IsNullOrWhiteSpace(_installedFabricVersion))
                return;
        }

        SetBusy(true);
        InstallProgress.Value = 0;

        try
        {
            var launcher = CreateLauncher();

            // Проверяет файлы и докачивает только отсутствующие или повреждённые.
            SetStatus("Проверка файлов игры…", 5);
            await launcher.InstallAsync(_installedFabricVersion);

            var launchOptions = new MLaunchOption
            {
                Session = MSession.CreateOfflineSession(nickname),
                MinimumRamMb = 1024,
                MaximumRamMb = 4096,
                GameLauncherName = "Bloodrusher",
                GameLauncherVersion = "0.2.0",
                ServerIp = ServerAddress,
                ServerPort = ServerPort
            };

            SetStatus("Запуск Minecraft и подключение к BloodRusher…", 99);
            var process = await launcher.BuildProcessAsync(
                _installedFabricVersion, launchOptions);

            if (!process.Start())
                throw new InvalidOperationException("Windows не смог запустить процесс Minecraft.");

            SetStatus("Minecraft запущен. Подключаемся к BloodRusher!", 100);
            Close();
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось запустить игру.", 0);
            MessageBox.Show(
                $"Ошибка запуска:\n\n{ex.Message}\n\nПапка игры: {_gameDirectory}",
                "Bloodrusher Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (IsLoaded)
                SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BrowseButton.IsEnabled = !busy;
        NicknameBox.IsEnabled = !busy;
        InstallButton.IsEnabled = !busy;
        PlayButton.IsEnabled = !busy;
    }

    private void SetStatus(string message, double progress)
    {
        StatusText.Text = message;
        InstallProgress.Value = progress;
    }

    private sealed class LauncherSettings
    {
        public string GameDirectory { get; set; } = "";
    }

    private sealed class InstallMarker
    {
        public string MinecraftVersion { get; set; } = "";
        public string FabricVersionName { get; set; } = "";
    }
}