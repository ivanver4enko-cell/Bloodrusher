using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ModLoaders.FabricMC;
using CmlLib.Core.ProcessBuilder;

namespace BloodrusherLauncher;

public partial class MainWindow : Window
{
    private const string MinecraftVersion = "1.21.4";
    private readonly string _gameDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ".bloodrusher", "game");

    private bool _launching;

    public MainWindow()
    {
        InitializeComponent();
        NicknameBox.Text = Environment.UserName.Length is >= 3 and <= 16
            && Regex.IsMatch(Environment.UserName, "^[A-Za-z0-9_]+$")
            ? Environment.UserName
            : "Player";
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_launching) return;

        var nickname = NicknameBox.Text.Trim();
        if (!Regex.IsMatch(nickname, "^[A-Za-z0-9_]{3,16}$"))
        {
            MessageBox.Show("Ник должен содержать 3–16 символов: латинские буквы, цифры или подчёркивание.",
                "Некорректный ник", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _launching = true;
        PlayButton.IsEnabled = false;
        NicknameBox.IsEnabled = false;
        InstallProgress.Value = 0;

        try
        {
            Directory.CreateDirectory(_gameDirectory);
            SetStatus("Подготовка игрового клиента…", 3);

            var minecraftPath = new MinecraftPath(_gameDirectory);
            var launcher = new MinecraftLauncher(minecraftPath);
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

            using var httpClient = new HttpClient();
            var fabricInstaller = new FabricInstaller(httpClient);
            SetStatus("Установка Fabric для Minecraft 1.21.4…", 5);
            var fabricVersionName = await fabricInstaller.Install(MinecraftVersion, minecraftPath);

            SetStatus("Загрузка Minecraft, библиотек, ресурсов и Java…", 10);
            await launcher.InstallAsync(fabricVersionName);

            var launchOptions = new MLaunchOption
            {
                Session = MSession.CreateOfflineSession(nickname),
                MinimumRamMb = 1024,
                MaximumRamMb = 4096,
                GameLauncherName = "Bloodrusher",
                GameLauncherVersion = "0.1.0"
            };

            SetStatus("Запуск Minecraft…", 99);
            var process = await launcher.BuildProcessAsync(fabricVersionName, launchOptions);
            if (!process.Start())
                throw new InvalidOperationException("Windows не смог запустить процесс Minecraft.");

            SetStatus("Minecraft запущен. Приятной игры!", 100);
            Close();
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось запустить игру.", 0);
            MessageBox.Show(
                $"Ошибка запуска:\n\n{ex.Message}\n\nПапка игры: %AppData%\\.bloodrusher\\game",
                "Bloodrusher Launcher", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _launching = false;
            if (IsLoaded)
            {
                PlayButton.IsEnabled = true;
                NicknameBox.IsEnabled = true;
            }
        }
    }

    private void SetStatus(string message, double progress)
    {
        StatusText.Text = message;
        InstallProgress.Value = progress;
    }
}