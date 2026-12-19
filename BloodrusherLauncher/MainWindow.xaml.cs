using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using CmlLib.Core;
using CmlLib.Core.Auth;
using CmlLib.Core.ProcessBuilder;

namespace BloodrusherLauncher;

public partial class MainWindow : Window
{
    private const string MinecraftVersion = "1.21.4";
    private const string ServerAddress = "5.231.75.24";
    private const int ServerPort = 25707;
    private readonly ApiClient _api = new();
    private readonly string _root = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    private string? _token;
    private string? _savedLogin;
    private bool _registerMode;
    private bool _busy;
    private List<PlayerProfile> _profiles = [];

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closed += (_, _) => _api.Dispose();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var saved = SessionStore.Load();
        _token = saved?.Token;
        _savedLogin = saved?.Login;

        if (string.IsNullOrWhiteSpace(_token))
        {
            ShowAuth();
            return;
        }

        _api.AccessToken = _token;
        try { await ShowDashboardAsync(); }
        catch (Exception ex)
        {
            // A network outage must not destroy a valid locally protected session.
            // Keep the token so the launcher can retry profile loading on the next start.
            ShowAuth();
            LoginBox.Text = _savedLogin ?? "";
            AuthMessage.Text = "Не удалось восстановить сессию. Проверьте подключение к серверу и войдите повторно. " + ex.Message;
        }
    }

    private void ShowAuth()
    {
        AuthView.Visibility = Visibility.Visible;
        DashboardView.Visibility = Visibility.Collapsed;
        AuthMessage.Text = "";
        PasswordBox.Clear();
        LoginBox.Focus();
    }

    private void SetAuthMode()
    {
        AuthTitle.Text = _registerMode ? "Создать Bloodrusher ID" : "С возвращением";
        AuthSubtitle.Text = _registerMode
            ? "Создайте аккаунт. Игровые ники будут отдельными профилями."
            : "Войдите в аккаунт, чтобы открыть свои игровые профили.";
        AuthActionButton.Content = _registerMode ? "СОЗДАТЬ АККАУНТ" : "ВОЙТИ";
        AuthModeButton.Content = _registerMode ? "У меня уже есть аккаунт" : "Создать аккаунт";
        AuthMessage.Text = "";
    }

    private void AuthModeButton_Click(object sender, RoutedEventArgs e)
    {
        _registerMode = !_registerMode;
        SetAuthMode();
    }

    private async void AuthActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var login = LoginBox.Text.Trim();
        var password = PasswordBox.Password;
        SetBusy(true);
        try
        {
            AuthResponse response = _registerMode
                ? await _api.RegisterAsync(login, password)
                : await _api.LoginAsync(login, password);

            _token = response.AccessToken;
            _savedLogin = response.Login;
            _api.AccessToken = _token;
            SessionStore.Save(_token, _savedLogin);
            await ShowDashboardAsync();
        }
        catch (Exception ex)
        {
            AuthMessage.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async Task ShowDashboardAsync()
    {
        _api.AccessToken = _token;
        _profiles = await _api.GetProfilesAsync();
        ProfilesCombo.ItemsSource = _profiles;
        if (_profiles.Count > 0) ProfilesCombo.SelectedIndex = 0;
        AccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        AuthView.Visibility = Visibility.Collapsed;
        DashboardView.Visibility = Visibility.Visible;
        DashboardMessage.Text = _profiles.Count == 0
            ? "Создайте первый игровой профиль, чтобы начать игру."
            : "";
        DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
        GameStatus.Text = $"Minecraft Java {MinecraftVersion}  •  Fabric  •  {ServerAddress}:{ServerPort}";
    }

    private async void CreateProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var nickname = NewProfileBox.Text.Trim();
        SetBusy(true);
        try
        {
            var profile = await _api.CreateProfileAsync(nickname);
            _profiles.Add(profile);
            ProfilesCombo.ItemsSource = null;
            ProfilesCombo.ItemsSource = _profiles;
            ProfilesCombo.SelectedItem = _profiles.FirstOrDefault(x => x.Id == profile.Id);
            NewProfileBox.Clear();
            DashboardMessage.Text = $"Профиль {profile.Nickname} создан.";
            DashboardMessage.Foreground = System.Windows.Media.Brushes.LightGreen;
        }
        catch (Exception ex)
        {
            DashboardMessage.Text = ex.Message;
            DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        finally { SetBusy(false); }
    }

    private async void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        try { await _api.LogoutAsync(); } catch { }
        _token = null;
        _savedLogin = null;
        _api.AccessToken = null;
        SessionStore.Clear();
        _profiles.Clear();
        ProfilesCombo.ItemsSource = null;
        LoginBox.Clear();
        PasswordBox.Clear();
        _registerMode = false;
        SetAuthMode();
        ShowAuth();
        SetBusy(false);
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (ProfilesCombo.SelectedItem is not PlayerProfile profile)
        {
            DashboardMessage.Text = "Сначала создайте и выберите игровой профиль.";
            DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
            return;
        }

        SetBusy(true);
        GameProgress.Value = 0;
        try
        {
            var gamePath = Path.Combine(_root, "game");
            var markerPath = Path.Combine(_root, "bloodrusher-install.json");
            if (!File.Exists(markerPath))
                throw new InvalidOperationException("Не найден файл установки. Запустите BloodrusherSetup ещё раз.");

            var marker = JsonSerializer.Deserialize<InstallMarker>(await File.ReadAllTextAsync(markerPath))
                         ?? throw new InvalidOperationException("Повреждён файл установки Bloodrusher.");
            if (string.IsNullOrWhiteSpace(marker.FabricVersionName))
                throw new InvalidOperationException("Не найдена установленная версия Fabric.");

            await EnsureClientModsAsync(gamePath);
            var launcher = new MinecraftLauncher(new MinecraftPath(gamePath));
            launcher.FileProgressChanged += (_, args) => Dispatcher.BeginInvoke(() =>
            {
                var value = args.TotalTasks > 0 ? (double)args.ProgressedTasks / args.TotalTasks * 100 : 0;
                GameProgress.Value = Math.Clamp(value, 0, 100);
                GameStatus.Text = "Проверка ресурсов: " + args.Name;
            });

            await launcher.InstallAsync(marker.FabricVersionName);

            // Issue the 90-second one-time ticket only after any required downloads finish.
            GameStatus.Text = "Запрашиваем одноразовый пропуск...";
            var ticket = await _api.CreateTicketAsync(profile.Id);
            var session = new MSession(profile.Nickname, "bloodrusher", profile.Id.ToString("N"));
            var options = new MLaunchOption
            {
                Session = session,
                MinimumRamMb = 1024,
                MaximumRamMb = 4096,
                GameLauncherName = "Bloodrusher",
                GameLauncherVersion = "0.3.0",
                ServerIp = ServerAddress,
                ServerPort = ServerPort,
                ExtraJvmArguments = new[] { new MArgument("-Dbloodrusher.ticket=" + ticket.Ticket) }
            };

            GameStatus.Text = "Запускаем Minecraft и подключаемся к Bloodrusher...";
            var process = await launcher.BuildProcessAsync(marker.FabricVersionName, options);
            if (!process.Start())
                throw new InvalidOperationException("Windows не смог запустить Minecraft.");

            GameProgress.Value = 100;
            Close();
        }
        catch (Exception ex)
        {
            GameStatus.Text = "Не удалось запустить Minecraft.";
            DashboardMessage.Text = ex.Message;
            DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        finally
        {
            if (IsLoaded) SetBusy(false);
        }
    }

    private async Task EnsureClientModsAsync(string gamePath)
    {
        var resources = Path.Combine(_root, "resources");
        var mods = Path.Combine(gamePath, "mods");
        Directory.CreateDirectory(mods);

        var bundledMod = Path.Combine(resources, "BloodrusherAuthClient-0.2.0.jar");
        var bundledApi = Path.Combine(resources, "fabric-api-0.119.2+1.21.4.jar");
        if (!File.Exists(bundledMod) || !File.Exists(bundledApi))
            throw new FileNotFoundException("Не найдены клиентские файлы Bloodrusher. Переустановите лаунчер.");

        await CopyIfDifferentAsync(bundledMod, Path.Combine(mods, Path.GetFileName(bundledMod)));
        await CopyIfDifferentAsync(bundledApi, Path.Combine(mods, Path.GetFileName(bundledApi)));
    }

    private static async Task CopyIfDifferentAsync(string source, string destination)
    {
        if (File.Exists(destination))
        {
            await using var sourceStream = File.OpenRead(source);
            await using var destinationStream = File.OpenRead(destination);
            var sourceHash = await SHA256.HashDataAsync(sourceStream);
            var destinationHash = await SHA256.HashDataAsync(destinationStream);

            if (CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
                return;
        }

        // Write to a temporary file first so an interrupted copy never leaves a truncated mod JAR.
        var temporaryPath = destination + ".bloodrusher-tmp";
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await input.CopyToAsync(output);
                await output.FlushAsync();
            }

            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        AuthActionButton.IsEnabled = !busy;
        AuthModeButton.IsEnabled = !busy;
        CreateProfileButton.IsEnabled = !busy;
        ProfilesCombo.IsEnabled = !busy;
        PlayButton.IsEnabled = !busy;
        LogoutButton.IsEnabled = !busy;
    }

    private sealed class InstallMarker
    {
        public string MinecraftVersion { get; set; } = "";
        public string FabricVersionName { get; set; } = "";
    }
}