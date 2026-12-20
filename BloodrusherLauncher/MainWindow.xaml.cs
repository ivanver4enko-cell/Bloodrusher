using System.IO;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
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
    private int _maximumRamMb = 4096;
    private string _gamePath = "";
    private string _theme = "crimson";
    private string _language = "ru";
    private bool _loadingSettings;
    private bool _syncingRamControls;
    private int _heroSlideIndex;
    private List<PlayerProfile> _profiles = [];

    private static readonly (string Eyebrow, string Title, string Subtitle, string ImageKey)[] HeroSlides =
    [
        ("НОВЫЙ СЕЗОН", "BATTLE ROYALE", "СЕЗОН VII — «БАГРОВЫЙ РАССВЕТ»", "NewsSeasonArt"),
        ("ОБНОВЛЕНИЕ ИГРОВОГО МИРА", "ГЕНЕТИКА РАСТЕНИЙ", "Селекция, наследование генов и развитие игровых культур.", "NewsGeneticsArt"),
        ("СОБЫТИЯ СЕРВЕРА", "НОВЫЕ ВОЗМОЖНОСТИ", "Испытания, награды и новые игровые активности.", "NewsFestivalArt")
    ];

    public MainWindow()
    {
        App.WriteDiagnostic("MainWindow constructor started");
        try
        {
            InitializeComponent();
            App.WriteDiagnostic("MainWindow XAML initialized");

            InitializeSettings();
            UpdateHeroSlide();
            App.WriteDiagnostic("Launcher settings initialized",
                details: $"Game folder: {_gamePath}; RAM: {_maximumRamMb} MB; theme: {_theme}");

            Loaded += MainWindow_Loaded;
            Closed += (_, _) => _api.Dispose();
        }
        catch (Exception ex)
        {
            // The application-level exception handler displays one error dialog and records the full stack trace.
            App.WriteDiagnostic("MainWindow constructor failed", ex);
            throw;
        }
    }

    private void ToggleMaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaximizeButton();
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e) => UpdateMaximizeButton();

    private void UpdateMaximizeButton()
    {
        if (MaximizeWindowButton is null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeWindowButton.Content = maximized ? "❐" : "□";
        MaximizeWindowButton.ToolTip = maximized ? "Восстановить окно" : "Развернуть окно";
    }

    private void HeaderAccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (DashboardView.Visibility == Visibility.Visible)
            ProfilesNavButton_Click(sender, e);
        else
            LoginBox.Focus();
    }

    private void HeroPreviousButton_Click(object sender, RoutedEventArgs e)
    {
        _heroSlideIndex = (_heroSlideIndex - 1 + HeroSlides.Length) % HeroSlides.Length;
        UpdateHeroSlide();
    }

    private void HeroNextButton_Click(object sender, RoutedEventArgs e)
    {
        _heroSlideIndex = (_heroSlideIndex + 1) % HeroSlides.Length;
        UpdateHeroSlide();
    }

    private void UpdateHeroSlide()
    {
        if (HeroSlides.Length == 0 || HeroBackgroundImage is null) return;
        var slide = HeroSlides[_heroSlideIndex];
        HeroEyebrowText.Text = slide.Eyebrow;
        HeroTitleText.Text = slide.Title;
        HeroSubtitleText.Text = slide.Subtitle;
        HeroBackgroundImage.Source = FindResource(slide.ImageKey) as System.Windows.Media.ImageSource;
        HeroSlideIndicator.Text = $"{_heroSlideIndex + 1:00} / {HeroSlides.Length:00}";
    }

    private void HeroActionButton_Click(object sender, RoutedEventArgs e)
    {
        ShopNavButton_Click(sender, e);
        ShopMessage.Text = "Открыта витрина Bloodrusher. Покупки появятся после подключения платёжного API.";
    }

    private void Header_DragMove(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as System.Windows.DependencyObject;
        while (source is not null)
        {
            if (source is Button)
                return;
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }

        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            try { DragMove(); }
            catch (InvalidOperationException) { }
        }
    }

    private void MinimizeWindowButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void CloseWindowButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        App.WriteDiagnostic("MainWindow Loaded event fired");

        if (Environment.GetCommandLineArgs().Any(arg => arg.Equals("--ui-smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            RunUiSmokeTest();
            return;
        }

        var saved = SessionStore.Load();
        _token = saved?.Token;
        _savedLogin = saved?.Login;

        if (string.IsNullOrWhiteSpace(_token))
        {
            App.WriteDiagnostic("No saved session; showing authentication screen");
            ShowAuth();
            return;
        }

        _api.AccessToken = _token;
        try
        {
            App.WriteDiagnostic("Restoring saved session");
            await ShowDashboardAsync();
            App.WriteDiagnostic("Saved session restored");
        }
        catch (Exception ex)
        {
            App.WriteDiagnostic("Saved session restore failed; showing authentication screen", ex);
            // A network outage must not destroy a valid locally protected session.
            // Keep the token so the launcher can retry profile loading on the next start.
            ShowAuth();
            LoginBox.Text = _savedLogin ?? "";
            AuthMessage.Text = "Не удалось восстановить сессию. Проверьте подключение к серверу и войдите повторно. " + ex.Message;
        }
    }

    private string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bloodrusher", "launcher-settings.json");

    private void InitializeSettings()
    {
        _loadingSettings = true;
        var totalRamMb = GetTotalPhysicalMemoryMb();
        var safeMaximum = Math.Min(16384, Math.Max(1024, totalRamMb - 2048));
        var choices = new[] { 1024, 2048, 3072, 4096, 5120, 6144, 7168, 8192, 9216, 10240, 11264, 12288, 13312, 14336, 15360, 16384 }
            .Where(v => v <= safeMaximum).ToArray();
        if (choices.Length == 0) choices = [1024];

        RamSlider.Minimum = choices[0];
        RamSlider.Maximum = choices[^1];
        RamSlider.TickFrequency = 1024;
        RamSlider.IsSnapToTickEnabled = true;

        foreach (var value in choices)
            RamCombo.Items.Add(new ComboBoxItem { Content = (value / 1024.0).ToString("0.#") + " ГБ", Tag = value });

        LauncherSettings settings = new();
        try
        {
            if (File.Exists(SettingsFilePath))
                settings = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(SettingsFilePath)) ?? new LauncherSettings();
        }
        catch { }
        _gamePath = string.IsNullOrWhiteSpace(settings.GamePath) ? Path.Combine(_root, "game") : settings.GamePath;
        // Only the Crimson theme is implemented in this release.
        _theme = "crimson";
        _language = "ru";
        var requestedRam = Math.Clamp(settings.MaximumRamMb, (int)RamSlider.Minimum, (int)RamSlider.Maximum);
        var selected = RamCombo.Items.Cast<ComboBoxItem>()
            .OrderBy(item => Math.Abs((int)item.Tag - requestedRam))
            .FirstOrDefault();
        if (selected is not null)
        {
            RamCombo.SelectedItem = selected;
            _maximumRamMb = (int)selected.Tag;
            RamSlider.Value = _maximumRamMb;
        }
        GameFolderPathBox.Text = _gamePath;
        LanguageCombo.SelectedIndex = 0;
        ApplyTheme(_theme);
        _loadingSettings = false;
        UpdateRamLabel();
    }

    private static int GetTotalPhysicalMemoryMb()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysicalMemory == 0)
            return 4096; // Conservative fallback if Windows cannot report physical memory.

        return (int)Math.Clamp(status.TotalPhysicalMemory / 1024UL / 1024UL, 2048UL, (ulong)int.MaxValue);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysicalMemory;
        public ulong AvailablePhysicalMemory;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private void SetActiveNavigation(Button active)
    {
        var inactiveBackground = System.Windows.Media.Brushes.Transparent;
        var inactiveBorder = System.Windows.Media.Brushes.Transparent;
        var activeBackground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(74, 20, 40));
        var activeBorder = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(245, 45, 89));

        foreach (var button in new[] { HomeNavButton, ProfilesNavButton, ShopNavButton, SettingsNavButton })
        {
            var isActive = ReferenceEquals(button, active);
            button.Background = isActive ? activeBackground : inactiveBackground;
            button.BorderBrush = isActive ? activeBorder : inactiveBorder;
            button.Foreground = isActive
                ? System.Windows.Media.Brushes.White
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(213, 201, 207));
        }
    }

    private void HideContentPages()
    {
        HomePage.Visibility = Visibility.Collapsed;
        ProfilePage.Visibility = Visibility.Collapsed;
        ShopPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
    }

    private void ShowHomePage()
    {
        HideContentPages();
        HomePage.Visibility = Visibility.Visible;
        SetActiveNavigation(HomeNavButton);
    }

    private void HomeNavButton_Click(object sender, RoutedEventArgs e) => ShowHomePage();

    private void ProfilesNavButton_Click(object sender, RoutedEventArgs e)
    {
        HideContentPages();
        ProfilePage.Visibility = Visibility.Visible;
        SetActiveNavigation(ProfilesNavButton);
        ProfilePageCombo.ItemsSource = _profiles;
        ProfilePageCombo.SelectedItem = ProfilesCombo.SelectedItem;
        ProfileAccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        TopAccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        ProfilePageMessage.Text = _profiles.Count == 0 ? "Создайте первый игровой профиль." : "";
    }

    private void ShopNavButton_Click(object sender, RoutedEventArgs e)
    {
        HideContentPages();
        ShopPage.Visibility = Visibility.Visible;
        SetActiveNavigation(ShopNavButton);
        ShopMessage.Text = "Каталог отображает разделы из макета. Серверный каталог и оплата пока не подключены.";
    }

    private void ProfilesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesCombo.SelectedItem is PlayerProfile selected && ProfilePageCombo is not null &&
            ProfilePageCombo.ItemsSource is not null)
            ProfilePageCombo.SelectedItem = selected;
    }

    private void ProfilePageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilePageCombo.SelectedItem is PlayerProfile selected && ProfilesCombo is not null)
            ProfilesCombo.SelectedItem = selected;
    }

    private static bool IsValidProfileNickname(string nickname) =>
        System.Text.RegularExpressions.Regex.IsMatch(nickname, @"^[A-Za-z0-9_]{3,16}$");

    private async void ProfileCreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var nickname = ProfileNewNicknameBox.Text.Trim();
        if (!IsValidProfileNickname(nickname))
        {
            ProfilePageMessage.Text = "Ник должен содержать 3–16 латинских букв, цифр или подчёркиваний.";
            ProfileNewNicknameBox.Focus();
            return;
        }
        SetBusy(true);
        try
        {
            var profile = await _api.CreateProfileAsync(nickname);
            _profiles.Add(profile);
            RefreshProfileBindings(profile);
            ProfileNewNicknameBox.Clear();
            ProfilePageMessage.Text = $"Профиль {profile.Nickname} создан.";
        }
        catch (Exception ex) { ProfilePageMessage.Text = ex.Message; }
        finally { SetBusy(false); }
    }

    private async void RefreshProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var selectedId = (ProfilesCombo.SelectedItem as PlayerProfile)?.Id;
            _profiles = await _api.GetProfilesAsync();
            var selected = _profiles.FirstOrDefault(p => p.Id == selectedId) ?? _profiles.FirstOrDefault();
            RefreshProfileBindings(selected);
            ProfilePageMessage.Text = $"Список обновлён. Профилей: {_profiles.Count}.";
        }
        catch (Exception ex) { ProfilePageMessage.Text = "Не удалось обновить список: " + ex.Message; }
        finally { SetBusy(false); }
    }

    private void RefreshProfileBindings(PlayerProfile? selected)
    {
        ProfilesCombo.ItemsSource = null;
        ProfilesCombo.ItemsSource = _profiles;
        ProfilePageCombo.ItemsSource = null;
        ProfilePageCombo.ItemsSource = _profiles;
        if (selected is not null)
        {
            ProfilesCombo.SelectedItem = selected;
            ProfilePageCombo.SelectedItem = selected;
        }
    }

    private void CopyProfileIdButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilePageCombo.SelectedItem is not PlayerProfile profile)
        {
            ProfilePageMessage.Text = "Сначала выберите игровой профиль.";
            return;
        }

        try
        {
            Clipboard.SetText(profile.Id.ToString());
            ProfilePageMessage.Text = "ID профиля скопирован.";
        }
        catch (Exception ex)
        {
            ProfilePageMessage.Text = "Не удалось скопировать ID: " + ex.Message;
        }
    }

    private string GetSkinsDirectory()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bloodrusher", "skins");
        Directory.CreateDirectory(path);
        return path;
    }

    private void ImportSkinButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilePageCombo.SelectedItem is not PlayerProfile profile)
        {
            ProfilePageMessage.Text = "Сначала выберите игровой профиль.";
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "PNG skin (*.png)|*.png", Title = "Выберите PNG-файл скина" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var fileInfo = new FileInfo(dialog.FileName);
            if (fileInfo.Length is <= 0 or > 1024 * 1024)
                throw new InvalidDataException("Размер PNG должен быть от 1 байта до 1 МБ.");

            using (var stream = File.OpenRead(dialog.FileName))
            {
                Span<byte> header = stackalloc byte[24];
                if (stream.Read(header) != header.Length ||
                    !header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                    !header.Slice(12, 4).SequenceEqual("IHDR"u8))
                    throw new InvalidDataException("Файл не является корректным PNG.");

                var width = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(16, 4));
                var height = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(20, 4));
                if (width != 64 || height is not (32 or 64))
                    throw new InvalidDataException("Скин Minecraft должен иметь размер 64×64 или 64×32 пикселя.");

                stream.Position = 0;
                var decoder = BitmapDecoder.Create(
                    stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                    throw new InvalidDataException("PNG не содержит изображения.");
            }

            var destination = Path.Combine(GetSkinsDirectory(), profile.Id.ToString("N") + ".png");
            var temporaryPath = destination + ".tmp";
            try
            {
                File.Copy(dialog.FileName, temporaryPath, true);
                File.Move(temporaryPath, destination, true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            ProfilePageMessage.Text = "Скин проверен и сохранён локально. На сервер он не загружен.";
        }
        catch (Exception ex)
        {
            ProfilePageMessage.Text = "Не удалось импортировать скин: " + ex.Message;
        }
    }

    private void OpenSkinsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = GetSkinsDirectory();
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ProfilePageMessage.Text = "Не удалось открыть папку скинов: " + ex.Message;
        }
    }

    private void ResetSkinButton_Click(object sender, RoutedEventArgs e)
    {
        if (ProfilePageCombo.SelectedItem is not PlayerProfile profile)
        {
            ProfilePageMessage.Text = "Сначала выберите игровой профиль.";
            return;
        }

        try
        {
            var path = Path.Combine(GetSkinsDirectory(), profile.Id.ToString("N") + ".png");
            if (File.Exists(path))
            {
                File.Delete(path);
                ProfilePageMessage.Text = "Локальный скин удалён. Серверный скин не изменён.";
            }
            else
            {
                ProfilePageMessage.Text = "Для этого профиля нет сохранённого локального скина.";
            }
        }
        catch (Exception ex)
        {
            ProfilePageMessage.Text = "Не удалось удалить локальный скин: " + ex.Message;
        }
    }

    private void ShopAllButton_Click(object sender, RoutedEventArgs e) => SetShopCategory(null);
    private void ShopPrivilegesButton_Click(object sender, RoutedEventArgs e) => SetShopCategory(ShopPrivilegeCard);
    private void ShopCurrencyButton_Click(object sender, RoutedEventArgs e) => SetShopCategory(ShopCurrencyCard);
    private void ShopKitsButton_Click(object sender, RoutedEventArgs e) => SetShopCategory(ShopKitsCard);
    private void ShopPassButton_Click(object sender, RoutedEventArgs e) => SetShopCategory(ShopPassCard);

    private void SetShopCategory(Border? selected)
    {
        var cards = new[]
        {
            (Card: ShopPrivilegeCard, Row: 0, Column: 0, Margin: new Thickness(0, 0, 8, 8)),
            (Card: ShopCurrencyCard, Row: 0, Column: 1, Margin: new Thickness(8, 0, 0, 8)),
            (Card: ShopKitsCard, Row: 1, Column: 0, Margin: new Thickness(0, 8, 8, 0)),
            (Card: ShopPassCard, Row: 1, Column: 1, Margin: new Thickness(8, 8, 0, 0))
        };

        foreach (var item in cards)
        {
            item.Card.Visibility = selected is null || ReferenceEquals(selected, item.Card)
                ? Visibility.Visible : Visibility.Collapsed;

            if (selected is null)
            {
                Grid.SetRow(item.Card, item.Row);
                Grid.SetColumn(item.Card, item.Column);
                Grid.SetRowSpan(item.Card, 1);
                Grid.SetColumnSpan(item.Card, 1);
                item.Card.Margin = item.Margin;
            }
            else if (ReferenceEquals(selected, item.Card))
            {
                Grid.SetRow(item.Card, 0);
                Grid.SetColumn(item.Card, 0);
                Grid.SetRowSpan(item.Card, 2);
                Grid.SetColumnSpan(item.Card, 2);
                item.Card.Margin = new Thickness(0);
            }
        }

        var active = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(151, 23, 58));
        var inactive = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(64, 48, 58));
        ShopAllButton.Background = selected is null ? active : inactive;
        ShopPrivilegesButton.Background = selected == ShopPrivilegeCard ? active : inactive;
        ShopCurrencyButton.Background = selected == ShopCurrencyCard ? active : inactive;
        ShopKitsButton.Background = selected == ShopKitsCard ? active : inactive;
        ShopPassButton.Background = selected == ShopPassCard ? active : inactive;
        ShopMessage.Text = selected is null
            ? "Показаны все разделы магазина."
            : "Выбран раздел: " + (selected == ShopPrivilegeCard ? "Привилегии"
                : selected == ShopCurrencyCard ? "Валюта"
                : selected == ShopKitsCard ? "Наборы" : "Боевой пропуск") + ".";
    }

    private void ShopDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag?.ToString() ?? "выбранный раздел";
        ShopMessage.Text = $"«{item}»: подробное описание и состав появятся после подключения каталога магазина.";
    }

    private void CopyServerAddressButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText($"{ServerAddress}:{ServerPort}");
            CopyServerMessage.Text = "IP-адрес скопирован.";
        }
        catch (Exception ex)
        {
            CopyServerMessage.Text = "Не удалось скопировать адрес: " + ex.Message;
        }
    }

    private async void CheckServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        CheckServerButton.IsEnabled = false;
        var originalCaption = CheckServerButton.Content;
        CheckServerButton.Content = "ПРОВЕРКА...";
        var timer = Stopwatch.StartNew();
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(ServerAddress, ServerPort).WaitAsync(TimeSpan.FromSeconds(4));
            timer.Stop();
            ServerStatusDot.Fill = System.Windows.Media.Brushes.LightGreen;
            ServerStatusDot.ToolTip = "TCP-подключение установлено";
            ServerStatusLabel.Text = $"Сервер доступен • TCP {timer.ElapsedMilliseconds} мс";
            ServerStatusLabel.Foreground = System.Windows.Media.Brushes.LightGreen;
        }
        catch (Exception ex)
        {
            ServerStatusDot.Fill = System.Windows.Media.Brushes.Salmon;
            ServerStatusDot.ToolTip = "TCP-подключение не установлено";
            ServerStatusLabel.Text = ex is TimeoutException
                ? "Нет ответа за 4 секунды."
                : "Сервер недоступен по TCP.";
            ServerStatusLabel.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        finally
        {
            _busy = false;
            CheckServerButton.IsEnabled = true;
            CheckServerButton.Content = originalCaption;
        }
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
    {
        HideContentPages();
        SettingsPage.Visibility = Visibility.Visible;
        SetActiveNavigation(SettingsNavButton);
        SettingsMessage.Text = "";
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (RamCombo.SelectedItem is not ComboBoxItem selected || selected.Tag is not int ramMb)
        {
            SettingsMessage.Text = "Выберите объём памяти.";
            return;
        }
        try
        {
            var directory = Path.GetDirectoryName(SettingsFilePath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = SettingsFilePath + ".tmp";
            try
            {
                var json = JsonSerializer.Serialize(new LauncherSettings
                {
                    MaximumRamMb = ramMb, GamePath = _gamePath, Theme = _theme, Language = _language
                });
                File.WriteAllText(temporaryPath, json);
                File.Move(temporaryPath, SettingsFilePath, overwrite: true);
            }
            finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
            _maximumRamMb = ramMb;
            SettingsMessage.Text = "Настройки сохранены.";
        }
        catch (Exception ex) { SettingsMessage.Text = "Не удалось сохранить настройки: " + ex.Message; }
    }

    private void ChooseGameFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку Minecraft", Multiselect = false };
        if (Directory.Exists(_gamePath)) dialog.InitialDirectory = _gamePath;
        if (dialog.ShowDialog(this) != true) return;
        _gamePath = dialog.FolderName;
        GameFolderPathBox.Text = _gamePath;
        SettingsMessage.Text = "Путь изменён. Нажмите «Сохранить настройки».";
    }

    private void ResetGameFolderButton_Click(object sender, RoutedEventArgs e)
    {
        _gamePath = Path.Combine(_root, "game");
        GameFolderPathBox.Text = _gamePath;
        GameFolderPathBox.Text = _gamePath;
        SettingsMessage.Text = "Установлен путь по умолчанию. Сохраните настройки.";
    }

    private void OpenGameFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_gamePath);
            Process.Start(new ProcessStartInfo("explorer.exe", _gamePath) { UseShellExecute = true });
        }
        catch (Exception ex) { SettingsMessage.Text = "Не удалось открыть папку игры: " + ex.Message; }
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _theme = ThemeCrimsonRadio.IsChecked == true ? "crimson"
            : ThemeDarkRadio.IsChecked == true ? "dark" : "light";
        ApplyTheme(_theme);
        SettingsMessage.Text = "Тема изменена. Нажмите «Сохранить настройки».";
    }

    private void ApplyTheme(string theme)
    {
        if (ThemeCrimsonRadio is not null)
        {
            ThemeCrimsonRadio.IsChecked = theme == "crimson";
            ThemeDarkRadio.IsChecked = theme == "dark";
            ThemeLightRadio.IsChecked = theme == "light";
        }
        Background = theme == "light"
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(235, 230, 233))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 9, 15));
        if (theme == "light") Foreground = System.Windows.Media.Brushes.Black;
        else Foreground = System.Windows.Media.Brushes.White;
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LanguageCombo.SelectedItem is not ComboBoxItem item) return;
        _language = item.Tag?.ToString() ?? "ru";
        SettingsMessage.Text = "Для текущей версии доступен русский язык.";
    }

    private void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingSettings || _syncingRamControls || RamCombo is null || RamCombo.Items.Count == 0) return;

        var item = RamCombo.Items.Cast<ComboBoxItem>()
            .OrderBy(option => Math.Abs((int)option.Tag - e.NewValue))
            .First();
        _syncingRamControls = true;
        try
        {
            RamCombo.SelectedItem = item;
            _maximumRamMb = (int)item.Tag;
            RamSlider.Value = _maximumRamMb;
        }
        finally { _syncingRamControls = false; }

        UpdateRamLabel();
    }

    private void RamCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || _syncingRamControls ||
            RamCombo.SelectedItem is not ComboBoxItem item || item.Tag is not int value) return;

        _syncingRamControls = true;
        try
        {
            _maximumRamMb = value;
            RamSlider.Value = value;
        }
        finally { _syncingRamControls = false; }

        UpdateRamLabel();
    }

    private void UpdateRamLabel()
    {
        if (RamValueLabel is not null)
            RamValueLabel.Text = $"Выделено: {_maximumRamMb / 1024.0:0.#} ГБ";
    }

    private void ResetAllSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _loadingSettings = true;
        _gamePath = Path.Combine(_root, "game");
        _theme = "crimson";
        _language = "ru";
        var defaultRam = Math.Min(4096, (int)RamSlider.Maximum);
        var item = RamCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == defaultRam)
            ?? RamCombo.Items.Cast<ComboBoxItem>().Last();
        RamCombo.SelectedItem = item;
        _maximumRamMb = (int)item.Tag;
        RamSlider.Value = _maximumRamMb;
        GameFolderPathBox.Text = _gamePath;
        GameFolderPathBox.Text = _gamePath;
        LanguageCombo.SelectedIndex = 0;
        ApplyTheme(_theme);
        _loadingSettings = false;
        UpdateRamLabel();
        SettingsMessage.Text = "Параметры сброшены. Нажмите «Сохранить настройки», чтобы применить их постоянно.";
    }

    private void ShowAuth()
    {
        IsEnabled = true;
        IsHitTestVisible = true;
        Opacity = 1.0;
        MainContentRoot.IsEnabled = true;
        MainContentRoot.IsHitTestVisible = true;
        AuthView.IsEnabled = true;
        AuthView.IsHitTestVisible = true;
        AuthView.Opacity = 1.0;
        AuthView.Visibility = Visibility.Visible;
        DashboardView.Visibility = Visibility.Collapsed;
        TopAccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        AuthMessage.Text = "";
        PasswordBox.Clear();
        LoginBox.Focus();
        QueueInteractionProbe("authentication");
    }

    private void MainContentRoot_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var target = e.OriginalSource as DependencyObject;
        var targetType = target?.GetType().FullName ?? "unknown";
        App.WriteDiagnostic("Mouse input reached MainContentRoot",
            details: $"Target: {targetType}; Window enabled: {IsEnabled}; root enabled: {MainContentRoot.IsEnabled}; root hit-test visible: {MainContentRoot.IsHitTestVisible}");
    }

    private void RunUiSmokeTest()
    {
        try
        {
            AuthView.Visibility = Visibility.Visible;
            DashboardView.Visibility = Visibility.Collapsed;
            ShowAuth();
            if (!LoginBox.IsEnabled || !PasswordBox.IsEnabled || !AuthActionButton.IsEnabled)
                throw new InvalidOperationException("Authentication controls are not enabled.");

            // This test uses local UI actions only; it never contacts the live API or starts Minecraft.
            AuthView.Visibility = Visibility.Collapsed;
            DashboardView.Visibility = Visibility.Visible;
            MainContentRoot.IsEnabled = true;
            MainContentRoot.IsHitTestVisible = true;
            SetBusy(false);
            ShowHomePage();

            RaiseSmokeClick(ProfilesNavButton);
            EnsurePageVisible(ProfilePage, "Profile");
            RaiseSmokeClick(ShopNavButton);
            EnsurePageVisible(ShopPage, "Shop");
            RaiseSmokeClick(ShopPrivilegesButton);
            if (ShopPrivilegeCard.Visibility != Visibility.Visible ||
                ShopCurrencyCard.Visibility != Visibility.Collapsed ||
                ShopKitsCard.Visibility != Visibility.Collapsed ||
                ShopPassCard.Visibility != Visibility.Collapsed ||
                Grid.GetRowSpan(ShopPrivilegeCard) != 2 ||
                Grid.GetColumnSpan(ShopPrivilegeCard) != 2)
                throw new InvalidOperationException("Shop category filter did not isolate and expand the selected category.");

            RaiseSmokeClick(ShopAllButton);
            if (ShopPrivilegeCard.Visibility != Visibility.Visible ||
                ShopCurrencyCard.Visibility != Visibility.Visible ||
                ShopKitsCard.Visibility != Visibility.Visible ||
                ShopPassCard.Visibility != Visibility.Visible ||
                Grid.GetRowSpan(ShopPrivilegeCard) != 1 ||
                Grid.GetColumnSpan(ShopPrivilegeCard) != 1)
                throw new InvalidOperationException("Shop 'All sections' filter did not restore the four-card layout.");

            RaiseSmokeClick(ShopDetailsButton1);
            if (!ShopMessage.Text.Contains("Привилегии", StringComparison.Ordinal))
                throw new InvalidOperationException("Shop details button did not show contextual information.");

            RaiseSmokeClick(SettingsNavButton);
            EnsurePageVisible(SettingsPage, "Settings");

            if (RamCombo.Items.Count == 0)
                throw new InvalidOperationException("RAM selector contains no valid options.");
            RamCombo.SelectedIndex = RamCombo.Items.Count - 1;
            var expectedRam = (int)((ComboBoxItem)RamCombo.SelectedItem).Tag;
            if (_maximumRamMb != expectedRam || (int)RamSlider.Value != expectedRam)
                throw new InvalidOperationException("RAM slider and selector became out of sync.");
            RamSlider.Value = RamSlider.Minimum;
            var minRam = (int)((ComboBoxItem)RamCombo.Items[0]).Tag;
            if (_maximumRamMb != minRam || RamCombo.SelectedItem != RamCombo.Items[0])
                throw new InvalidOperationException("RAM slider did not select the nearest supported option.");

            RaiseSmokeClick(HeaderAccountButton);
            EnsurePageVisible(ProfilePage, "Header account navigation");
            RaiseSmokeClick(HomeNavButton);
            EnsurePageVisible(HomePage, "Home");
            RaiseSmokeClick(HeroNextButton);
            if (_heroSlideIndex != 1 || !HeroTitleText.Text.Contains("ГЕНЕТИКА", StringComparison.Ordinal))
                throw new InvalidOperationException("Hero carousel next button did not change the slide.");
            RaiseSmokeClick(HeroPreviousButton);
            if (_heroSlideIndex != 0)
                throw new InvalidOperationException("Hero carousel previous button did not restore the first slide.");

            // A long download must not grey out or block the whole interface.
            SetBusy(true);
            if (!HomeNavButton.IsEnabled || !SettingsNavButton.IsEnabled || !MainContentRoot.IsEnabled ||
                PlayButton.IsEnabled)
                throw new InvalidOperationException("Busy state blocked navigation or failed to disable the active action.");
            SetBusy(false);

            ValidateImageResources();
            ValidateImagePlacements();
            QueueInteractionProbe("dashboard");
            App.WriteDiagnostic("UI smoke test passed", details:
                "Authentication; navigation; shop filters/details; RAM synchronization; hero carousel; image resources; busy-state interactivity.");
        }
        catch (Exception ex)
        {
            App.WriteDiagnostic("UI smoke test FAILED", ex);
        }
    }

    private static void RaiseSmokeClick(Button button)
    {
        if (!button.IsEnabled || !button.IsHitTestVisible)
            throw new InvalidOperationException($"Button is not interactive: {button.Name}");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static void EnsurePageVisible(FrameworkElement page, string pageName)
    {
        if (page.Visibility != Visibility.Visible || !page.IsEnabled || !page.IsHitTestVisible)
            throw new InvalidOperationException($"{pageName} page did not become visible and interactive.");
    }

    private void ValidateImageResources()
    {
        foreach (var key in new[]
        {
            "WorldBackgroundArt", "NewsSeasonArt", "NewsGeneticsArt", "NewsFestivalArt",
            "ShopPrivilegesArt", "ShopCurrencyArt", "ShopKitsArt", "ShopPassArt"
        })
        {
            var artwork = FindResource(key);
            if (artwork is System.Windows.Media.DrawingImage vector && vector.Drawing is not null)
            {
                if (vector.CanFreeze) vector.Freeze();
            }
            else if (artwork is System.Windows.Media.Imaging.BitmapImage bitmap &&
                     bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
            {
                if (bitmap.CanFreeze) bitmap.Freeze();
            }
            else
            {
                throw new InvalidOperationException($"Artwork resource is missing, empty or unsupported: {key}.");
            }

            App.WriteDiagnostic("Validated artwork resource", details: key);
        }

        // Decode the emblem bitmap fully; artwork resources above may be vector or packaged bitmap.
        const string fileName = "bloodrusher-emblem.png";
        var uri = new Uri($"/BloodrusherLauncher;component/Assets/{fileName}", UriKind.Relative);
        var streamInfo = Application.GetResourceStream(uri)
            ?? throw new FileNotFoundException($"Packaged resource not found: {fileName}");

        using (streamInfo.Stream)
        {
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                streamInfo.Stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0 ||
                decoder.Frames[0].PixelWidth <= 0 ||
                decoder.Frames[0].PixelHeight <= 0)
                throw new InvalidDataException("Emblem PNG has no valid pixel frame.");

            App.WriteDiagnostic("Validated emblem PNG",
                details: $"{decoder.Frames[0].PixelWidth}x{decoder.Frames[0].PixelHeight}");
        }
    }

    private void ValidateImagePlacements()
    {
        // WPF does not instantiate visuals for Collapsed pages or off-screen content
        // inside a ScrollViewer. Validate all declared Image elements statically in CI,
        // and validate every visual that is currently materialized at runtime.
        var images = FindVisualChildren<System.Windows.Controls.Image>(this).ToList();
        if (images.Count == 0)
            throw new InvalidOperationException("The active WPF page has no instantiated image elements.");

        var broken = images
            .Select((image, index) => new { image, index })
            .Where(item => item.image.Source is null ||
                           item.image.IsHitTestVisible ||
                           item.image.Stretch == System.Windows.Media.Stretch.Fill)
            .ToList();

        if (broken.Count > 0)
            throw new InvalidOperationException(
                "Invalid image source, hit-testing or aspect ratio on instantiated image element(s): " +
                string.Join(", ", broken.Select(item => (item.index + 1).ToString())));

        App.WriteDiagnostic("Validated image placement",
            details: $"{images.Count} instantiated images have valid sources, preserve aspect ratios and do not intercept mouse input.");
    }

    private static IEnumerable<T> FindVisualChildren<T>(System.Windows.DependencyObject root)
        where T : System.Windows.DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T typed)
                yield return typed;

            foreach (var descendant in FindVisualChildren<T>(child))
                yield return descendant;
        }
    }

    private void QueueInteractionProbe(string viewName)
    {
        Dispatcher.BeginInvoke(new Action(() => LogInteractionProbe(viewName)));
    }

    private void LogInteractionProbe(string viewName)
    {
        try
        {
            var target = viewName == "dashboard" ? (FrameworkElement)PlayButton : LoginBox;
            var center = target.TranslatePoint(
                new System.Windows.Point(target.ActualWidth / 2.0, target.ActualHeight / 2.0), this);
            var hit = System.Windows.Media.VisualTreeHelper.HitTest(this, center)?.VisualHit;
            var current = hit;
            var hitInsideTarget = false;
            while (current is not null)
            {
                if (ReferenceEquals(current, target))
                {
                    hitInsideTarget = true;
                    break;
                }
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }

            var details =
                $"View: {viewName}; window enabled: {IsEnabled}; window hit-test: {IsHitTestVisible}; window opacity: {Opacity:0.00}; " +
                $"root enabled: {MainContentRoot.IsEnabled}; root hit-test: {MainContentRoot.IsHitTestVisible}; " +
                $"dashboard enabled: {DashboardView.IsEnabled}; dashboard hit-test: {DashboardView.IsHitTestVisible}; dashboard opacity: {DashboardView.Opacity:0.00}; " +
                $"target: {target.GetType().Name}; target enabled: {target.IsEnabled}; target hit-test: {target.IsHitTestVisible}; " +
                $"hit target: {hit?.GetType().FullName ?? "none"}; hit inside expected control: {hitInsideTarget}";

            App.WriteDiagnostic("UI interaction probe", details: details);
        }
        catch (Exception ex)
        {
            App.WriteDiagnostic("UI interaction probe failed", ex);
        }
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

        if (!System.Text.RegularExpressions.Regex.IsMatch(login, @"^[A-Za-z0-9_.-]{3,32}$"))
        {
            AuthMessage.Text = "Логин должен содержать 3–32 символа: латиницу, цифры, точку, дефис или подчёркивание.";
            LoginBox.Focus();
            return;
        }
        if (password.Length == 0 || password.Length > 128 || (_registerMode && password.Length < 10))
        {
            AuthMessage.Text = _registerMode
                ? "Для регистрации пароль должен содержать от 10 до 128 символов."
                : "Введите пароль длиной не более 128 символов.";
            PasswordBox.Focus();
            return;
        }

        SetBusy(true);
        AuthActionButton.Content = _registerMode ? "СОЗДАЁМ АККАУНТ..." : "ВХОДИМ...";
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
        finally
        {
            SetBusy(false);
            SetAuthMode();
        }
    }

    private async Task ShowDashboardAsync()
    {
        _api.AccessToken = _token;
        _profiles = await _api.GetProfilesAsync();
        ProfilesCombo.ItemsSource = _profiles;
        if (_profiles.Count > 0) ProfilesCombo.SelectedIndex = 0;
        AccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        TopAccountLabel.Text = _savedLogin ?? "Bloodrusher ID";
        AuthView.Visibility = Visibility.Collapsed;
        DashboardView.Visibility = Visibility.Visible;

        // A restored session must never leave the dashboard in a stale disabled/busy state.
        IsEnabled = true;
        IsHitTestVisible = true;
        Opacity = 1.0;
        MainContentRoot.IsEnabled = true;
        MainContentRoot.IsHitTestVisible = true;
        DashboardView.IsEnabled = true;
        DashboardView.IsHitTestVisible = true;
        DashboardView.Opacity = 1.0;

        DashboardMessage.Text = _profiles.Count == 0
            ? "Создайте первый игровой профиль, чтобы начать игру."
            : "";
        DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
        GameStatus.Text = $"Minecraft Java {MinecraftVersion}  •  Fabric  •  {ServerAddress}:{ServerPort}";
        ShowHomePage();
        SetBusy(false);
        QueueInteractionProbe("dashboard");
    }

    private async void CreateProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var nickname = NewProfileBox.Text.Trim();
        if (!IsValidProfileNickname(nickname))
        {
            DashboardMessage.Text = "Ник должен содержать 3–16 латинских букв, цифр или подчёркиваний.";
            DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
            NewProfileBox.Focus();
            return;
        }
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
        try
        {
            try { await _api.LogoutAsync(); } catch { /* Local logout must work during an API outage. */ }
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
        }
        catch (Exception ex)
        {
            DashboardMessage.Text = "Не удалось очистить локальную сессию: " + ex.Message;
            DashboardMessage.Foreground = System.Windows.Media.Brushes.Salmon;
        }
        finally { SetBusy(false); }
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
            var gamePath = Path.GetFullPath(_gamePath);
            Directory.CreateDirectory(gamePath);
            var markerPath = Path.Combine(_root, "bloodrusher-install.json");
            if (!File.Exists(markerPath))
                throw new InvalidOperationException("Не найден файл установки. Запустите BloodrusherSetup ещё раз.");

            var marker = JsonSerializer.Deserialize<InstallMarker>(await File.ReadAllTextAsync(markerPath))
                         ?? throw new InvalidOperationException("Повреждён файл установки Bloodrusher.");
            if (!string.Equals(marker.MinecraftVersion, MinecraftVersion, StringComparison.Ordinal))
                throw new InvalidOperationException($"Установщик подготовил Minecraft {marker.MinecraftVersion}, а лаунчер ожидает {MinecraftVersion}. Переустановите клиент.");
            if (string.IsNullOrWhiteSpace(marker.FabricVersionName))
                throw new InvalidOperationException("Не найдена установленная версия Fabric.");

            await EnsureClientModsAsync(gamePath);
            GameStatus.Text = "Подготавливаем клиент в: " + gamePath;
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
                MaximumRamMb = _maximumRamMb,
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

        // Disable only actions that can start a conflicting request or game process.
        // Navigation, settings, and informational controls remain responsive.
        AuthActionButton.IsEnabled = !busy;
        AuthModeButton.IsEnabled = !busy;
        LoginBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        CreateProfileButton.IsEnabled = !busy;
        ProfileCreateButton.IsEnabled = !busy;
        RefreshProfilesButton.IsEnabled = !busy;
        PlayButton.IsEnabled = !busy;
        LogoutButton.IsEnabled = !busy;
        CheckServerButton.IsEnabled = !busy;
        NewProfileBox.IsEnabled = !busy;
        ProfileNewNicknameBox.IsEnabled = !busy;
    }

    private sealed class LauncherSettings
    {
        public int MaximumRamMb { get; set; } = 4096;
        public string GamePath { get; set; } = "";
        public string Theme { get; set; } = "crimson";
        public string Language { get; set; } = "ru";
    }

    private sealed class InstallMarker
    {
        public string MinecraftVersion { get; set; } = "";
        public string FabricVersionName { get; set; } = "";
    }
}