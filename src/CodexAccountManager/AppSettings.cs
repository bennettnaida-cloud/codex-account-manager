using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexAccountManager;

public sealed class AppSettings
{
    [JsonIgnore] public bool LoadFailed { get; internal set; }
    public ThemeMode ThemeMode { get; set; } = ThemeMode.PureWhite;
    // Read the last theme selected in the preview builds once on upgrade.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ThemeMode? PreviewThemeMode { get; set; }
    public WindowsClientMode WindowsClientMode { get; set; } =
        global::CodexAccountManager.WindowsClientMode.OfficialCodex;
    public string? CurrentAccountName { get; set; }
    public string? ProjectPath { get; set; }
    public string? PatGatewayProxy { get; set; }
    // Structured proxy fields supersede PatGatewayProxy while retaining it for older
    // portable configurations.  The address is local by default; a null port means that
    // the UI should perform a loopback-only detector pass before starting the gateway.
    public string? PatGatewayProxyAddress { get; set; } = "127.0.0.1";
    public int? PatGatewayProxyPort { get; set; }
    public bool PatGatewayProxyAutoDetect { get; set; } = true;
    public string? PatGatewayProxyScheme { get; set; } = "http";
    // Optional local Xray/sing-box executable used to turn VLESS/VMess/Trojan/SS
    // subscription nodes into loopback HTTP proxies.  When empty, the manager probes
    // PATH, its bundled cores folder, and an already-running xray process; it never
    // downloads a binary automatically.
    public string? ProxyCorePath { get; set; }
    public bool PatGatewayEnabled { get; set; } = true;
    public bool CapacityRelayEnabled { get; set; }
    public bool PatAutoRotationEnabled { get; set; } = true;
    public double PatAutoRotationUsedPercentThreshold { get; set; } =
        PatAutoRotationPolicy.DefaultUsedPercentThreshold;
    public bool? AccountRotationEnabled { get; set; }
    // New installations and upgraded settings use CPA-style fill-first scheduling.
    // "failover" retains the former scheduler for compatibility/regression testing.
    public string AccountRotationStrategy { get; set; } = "fill-first";
    public Dictionary<string, string> AccountRotationPools { get; set; } =
        new(StringComparer.Ordinal);
    public List<string> AccountRotationPrimaryOrder { get; set; } = [];
    public List<string> AccountRotationBackupOrder { get; set; } = [];
    public string? AccountRotationPrimaryCursorAccountKey { get; set; }
    public string? AccountRotationBackupCursorAccountKey { get; set; }
    public Dictionary<string, DateTimeOffset> AccountRotationResetAtUtc { get; set; } =
        new(StringComparer.Ordinal);
    // Nullable so 2.2.8 can distinguish a pre-confirmation settings file from a
    // settings file that has already discarded the old "every 429 is exhaustion"
    // reset markers.  New confirmed gateway/official observations repopulate the map.
    public int? AccountRotationQuotaEvidenceVersion { get; set; }
    public Dictionary<string, bool> CodexFingerprintForwarding { get; set; } =
        new(StringComparer.Ordinal);
    // Fingerprint convergence is an explicit per-account mode.  Keep the legacy
    // boolean map above so older portable copies can still read/write the settings;
    // entries in this map take precedence when present.
    public Dictionary<string, string> CodexFingerprintModes { get; set; } =
        new(StringComparer.Ordinal);
    // Random, manager-owned seeds make converged identifiers stable for one account
    // without deriving them from a token, account id, or other secret credential.
    public Dictionary<string, string> CodexFingerprintSeeds { get; set; } =
        new(StringComparer.Ordinal);
    public bool AccountRotationSessionAffinityEnabled { get; set; } = true;
    public int AccountRotationSessionAffinityTtlSeconds { get; set; } = 3600;
    public Dictionary<string, string> ChatGptFeatureAccountBindings { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public int? WindowLeft { get; set; }
    public int? WindowTop { get; set; }
    public int? WindowWidth { get; set; }
    public int? WindowHeight { get; set; }
}

public enum WindowsClientMode
{
    OfficialCodex = 1
}

public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2,
    PorcelainLight = 3,
    NebulaDark = 4,
    AmethystDark = 5,
    AmethystLight = 6,
    PureWhite = 7,
    Galaxy = 8
}

public sealed class ThemePalette
{
    public required Color FormBackColor { get; init; }
    public required Color SurfaceColor { get; init; }
    public required Color SurfaceAltColor { get; init; }
    public required Color SidebarColor { get; init; }
    public required Color CardColor { get; init; }
    public required Color BorderColor { get; init; }
    public required Color DividerColor { get; init; }
    public required Color PrimaryColor { get; init; }
    public required Color PrimaryHoverColor { get; init; }
    public required Color PrimaryPressedColor { get; init; }
    public required Color AccentColor { get; init; }
    public required Color SecondaryAccentColor { get; init; }
    public required Color TertiaryAccentColor { get; init; }
    public required Color FocusColor { get; init; }
    public required Color SoftButtonColor { get; init; }
    public required Color SoftButtonHoverColor { get; init; }
    public required Color InputBackColor { get; init; }
    public required Color TextColor { get; init; }
    public required Color MutedTextColor { get; init; }
    public required Color StatusBackColor { get; init; }
    public required Color SuccessColor { get; init; }
    public required Color WarningColor { get; init; }
    public required Color DangerColor { get; init; }
    public required Color SidebarTextColor { get; init; }
    public required Color SidebarMutedTextColor { get; init; }
    public required Color SidebarHoverColor { get; init; }
    public required Color SidebarSelectedColor { get; init; }
    public required Color SidebarBorderColor { get; init; }
    public required Color HeroStartColor { get; init; }
    public required Color HeroEndColor { get; init; }
    public required Color HeroTextColor { get; init; }
    public required Color HeroMutedTextColor { get; init; }
    public required Color ShadowColor { get; init; }
    public required Color DisabledColor { get; init; }
    public required Color ProgressTrackColor { get; init; }
    public bool IsMinimalLight { get; init; }
}

public sealed class ThemeService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    // Deduplicate corrupt-file backups per (path, length, lastWriteUtc) so periodic
    // polling cannot flood disk with identical .bak copies of one damaged file.
    private static readonly ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc)> BackedUpCorruptSettings =
        new(StringComparer.OrdinalIgnoreCase);
    // The gateway and a newly opened Manager can briefly overlap while an update or
    // account switch is being adopted.  Serialize the small atomic settings replace
    // across those processes so a transient MoveFile sharing violation cannot bubble
    // out of a WinForms event and make the UI look as if it crashed.
    private static readonly Mutex SettingsWriteMutex =
        new(false, "Local\\CodexAccountManager.SettingsWrite");
    private readonly string _settingsPath;

    public bool SettingsLoadFailed { get; private set; }
    public string? LastCorruptSettingsBackupPath { get; private set; }

    public ThemeService(string rootPath)
    {
        _settingsPath = Path.Combine(rootPath, "appsettings.json");
    }

    public AppSettings LoadSettings()
    {
        _ = TryLoadSettings(out var settings, out _);
        return settings;
    }

    internal bool TryLoadSettings(out AppSettings settings, out Exception? error)
    {
        SettingsLoadFailed = false;
        LastCorruptSettingsBackupPath = null;
        settings = new AppSettings();
        error = null;
        if (!File.Exists(_settingsPath))
        {
            return true;
        }

        for (var attempt = 0; attempt < AtomicFilePersistence.DefaultAttempts; attempt++)
        {
            try
            {
                var json = AtomicFilePersistence.ReadAllTextWithRetry(_settingsPath, attempts: 1);
                if (string.IsNullOrWhiteSpace(json))
                {
                    throw new JsonException("Settings file is empty.");
                }
                var deserialized = JsonSerializer.Deserialize<AppSettings>(json) ??
                                   throw new JsonException("Settings file deserialized to null.");
                // Legacy value 0 selected the retired client; all desktop launches now use official Codex.
                deserialized.WindowsClientMode = WindowsClientMode.OfficialCodex;
                deserialized.ThemeMode = NormalizeThemeMode(deserialized.PreviewThemeMode ?? deserialized.ThemeMode);
                deserialized.PreviewThemeMode = null;
                deserialized.LoadFailed = false;
                settings = deserialized;
                return true;
            }
            catch (Exception ex) when (
                ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or JsonException or
                NotSupportedException)
            {
                error = ex;
                if (attempt + 1 < AtomicFilePersistence.DefaultAttempts)
                {
                    Thread.Sleep(30 * (attempt + 1));
                }
            }
        }

        SettingsLoadFailed = true;
        settings = new AppSettings { LoadFailed = true };
        if (error is JsonException or NotSupportedException)
        {
            LastCorruptSettingsBackupPath = TryBackupCorruptSettingsFile();
        }
        return false;
    }

    private string? TryBackupCorruptSettingsFile()
    {
        try
        {
            var fullPath = Path.GetFullPath(_settingsPath);
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return null;
            }
            var signature = (info.Length, info.LastWriteTimeUtc);
            if (BackedUpCorruptSettings.TryGetValue(fullPath, out var existing) &&
                existing == signature)
            {
                return null;
            }
            var backupPath = $"{fullPath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak";
            File.Copy(fullPath, backupPath, overwrite: false);
            BackedUpCorruptSettings[fullPath] = signature;
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    public void SaveSettings(AppSettings settings) =>
        SaveSettings(settings, allowOverwriteCorrupt: false);

    internal void SaveSettings(AppSettings settings, bool allowOverwriteCorrupt)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!allowOverwriteCorrupt && settings.LoadFailed && File.Exists(_settingsPath))
        {
            // Never allow an automatic startup/shutdown save of a fallback blank settings
            // object to overwrite a corrupt or transiently unreadable appsettings.json.
            return;
        }
        settings.WindowsClientMode = WindowsClientMode.OfficialCodex;
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var mutexAcquired = false;
        try
        {
            try
            {
                mutexAcquired = SettingsWriteMutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                mutexAcquired = true;
            }
            if (!mutexAcquired)
            {
                throw new IOException("Account Manager 设置文件正由另一个实例更新，请稍后重试。");
            }

            AtomicFilePersistence.WriteAllText(
                _settingsPath,
                JsonSerializer.Serialize(settings, JsonOptions));
            settings.LoadFailed = false;
            SettingsLoadFailed = false;
        }
        finally
        {
            if (mutexAcquired)
            {
                try
                {
                    SettingsWriteMutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex can be abandoned while the process is shutting down.
                }
            }
        }
    }

    internal static void ValidateOfficialClientMigration()
    {
        var root = Path.Combine(Path.GetTempPath(), "codex-client-migration-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var service = new ThemeService(root);
            var path = Path.Combine(root, "appsettings.json");
            foreach (var json in new[]
            {
                "{}",
                "{\"WindowsClientMode\":0,\"CurrentAccountName\":\"fixture\"}",
                "{\"WindowsClientMode\":1,\"CurrentAccountName\":\"fixture\"}"
            })
            {
                File.WriteAllText(path, json);
                if (!service.TryLoadSettings(out var settings, out _) ||
                    settings.WindowsClientMode != WindowsClientMode.OfficialCodex ||
                    (json != "{}" && settings.CurrentAccountName != "fixture"))
                    throw new InvalidOperationException("Official client migration changed account selection or retained a retired client.");
                service.SaveSettings(settings);
                using var saved = JsonDocument.Parse(File.ReadAllText(path));
                if (saved.RootElement.GetProperty("WindowsClientMode").GetInt32() != 1)
                    throw new InvalidOperationException("Official client migration was not persisted.");
            }
            if (new AppSettings().WindowsClientMode != WindowsClientMode.OfficialCodex ||
                new WindowsClientAccountProjection().ClientMode != WindowsClientMode.OfficialCodex)
                throw new InvalidOperationException("New settings and account projections must default to official Codex.");
            File.WriteAllText(path, "{\"ThemeMode\":5,\"PreviewThemeMode\":8}");
            var preview = service.LoadSettings();
            if (preview.ThemeMode != ThemeMode.Galaxy || preview.PreviewThemeMode != null)
                throw new InvalidOperationException("The theme selected in the preview did not migrate.");
            preview.ThemeMode = ThemeMode.AmethystDark;
            service.SaveSettings(preview);
            if (service.LoadSettings().ThemeMode != ThemeMode.AmethystDark)
                throw new InvalidOperationException("A stale preview preference replaced the newly selected theme.");
            // Corrupt JSON must be backed up, flag LoadFailed/SettingsLoadFailed, and never be overwritten by fallback saves.
            const string corruptJson = "{not-valid-json";
            File.WriteAllText(path, corruptJson);
            var fallback = service.LoadSettings();
            if (!service.SettingsLoadFailed || !fallback.LoadFailed ||
                string.IsNullOrWhiteSpace(service.LastCorruptSettingsBackupPath) ||
                !File.Exists(service.LastCorruptSettingsBackupPath))
                throw new InvalidOperationException("Corrupt appsettings.json was not flagged or backed up.");
            fallback.ProjectPath = root;
            service.SaveSettings(fallback);
            if (!string.Equals(File.ReadAllText(path), corruptJson, StringComparison.Ordinal))
                throw new InvalidOperationException("Fallback settings save overwrote corrupt appsettings.json.");
            File.WriteAllText(path, "{\"CurrentAccountName\":\"recovered\"}");
            var recovered = service.LoadSettings();
            if (service.SettingsLoadFailed || recovered.LoadFailed || recovered.CurrentAccountName != "recovered")
                throw new InvalidOperationException("ThemeService did not clear SettingsLoadFailed after recovery.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public ThemePalette GetPalette(ThemeMode mode)
    {
        var resolved = ResolveEffectiveThemeMode(mode);
        return resolved switch
        {
            ThemeMode.AmethystDark => CreateAmethystDarkPalette(),
            ThemeMode.AmethystLight => CreateAmethystLightPalette(),
            ThemeMode.Galaxy => CreateGalaxyPalette(),
            _ => CreatePureWhitePalette()
        };
    }

    internal static ThemeMode NormalizeThemeMode(ThemeMode mode) => mode switch
    {
        ThemeMode.PureWhite => ThemeMode.PureWhite,
        ThemeMode.Galaxy => ThemeMode.Galaxy,
        ThemeMode.Light or ThemeMode.PorcelainLight or ThemeMode.AmethystLight => ThemeMode.AmethystLight,
        ThemeMode.Dark or ThemeMode.NebulaDark or ThemeMode.AmethystDark => ThemeMode.AmethystDark,
        _ => ThemeMode.PureWhite
    };

    internal static ThemeMode ResolveEffectiveThemeMode(ThemeMode mode) =>
        NormalizeThemeMode(mode);

    private static ThemePalette CreateLightPalette()
    {
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(245, 247, 251),
            SurfaceColor = Color.FromArgb(255, 255, 255),
            SurfaceAltColor = Color.FromArgb(246, 248, 252),
            SidebarColor = Color.FromArgb(11, 20, 36),
            CardColor = Color.White,
            BorderColor = Color.FromArgb(227, 232, 241),
            DividerColor = Color.FromArgb(237, 241, 246),
            PrimaryColor = Color.FromArgb(88, 105, 246),
            PrimaryHoverColor = Color.FromArgb(106, 121, 255),
            PrimaryPressedColor = Color.FromArgb(70, 86, 216),
            AccentColor = Color.FromArgb(77, 141, 255),
            SecondaryAccentColor = Color.FromArgb(139, 92, 246),
            TertiaryAccentColor = Color.FromArgb(34, 184, 207),
            FocusColor = Color.FromArgb(99, 102, 241),
            SoftButtonColor = Color.FromArgb(250, 251, 253),
            SoftButtonHoverColor = Color.FromArgb(238, 243, 255),
            InputBackColor = Color.White,
            TextColor = Color.FromArgb(16, 24, 40),
            MutedTextColor = Color.FromArgb(104, 117, 138),
            StatusBackColor = Color.FromArgb(249, 251, 254),
            SuccessColor = Color.FromArgb(15, 159, 118),
            WarningColor = Color.FromArgb(199, 122, 8),
            DangerColor = Color.FromArgb(223, 75, 91),
            SidebarTextColor = Color.FromArgb(240, 245, 255),
            SidebarMutedTextColor = Color.FromArgb(151, 164, 188),
            SidebarHoverColor = Color.FromArgb(19, 35, 59),
            SidebarSelectedColor = Color.FromArgb(27, 49, 85),
            SidebarBorderColor = Color.FromArgb(42, 70, 111),
            HeroStartColor = Color.FromArgb(24, 43, 82),
            HeroEndColor = Color.FromArgb(67, 59, 126),
            HeroTextColor = Color.FromArgb(248, 250, 255),
            HeroMutedTextColor = Color.FromArgb(191, 204, 229),
            ShadowColor = Color.FromArgb(30, 44, 73),
            DisabledColor = Color.FromArgb(221, 226, 236),
            ProgressTrackColor = Color.FromArgb(230, 235, 244)
        };
    }

    private static ThemePalette CreateDarkPalette()
    {
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(7, 16, 29),
            SurfaceColor = Color.FromArgb(13, 27, 46),
            SurfaceAltColor = Color.FromArgb(18, 36, 59),
            SidebarColor = Color.FromArgb(5, 13, 24),
            CardColor = Color.FromArgb(16, 32, 57),
            BorderColor = Color.FromArgb(32, 58, 94),
            DividerColor = Color.FromArgb(28, 49, 79),
            PrimaryColor = Color.FromArgb(47, 107, 255),
            PrimaryHoverColor = Color.FromArgb(74, 127, 255),
            PrimaryPressedColor = Color.FromArgb(37, 89, 212),
            AccentColor = Color.FromArgb(34, 211, 238),
            SecondaryAccentColor = Color.FromArgb(96, 165, 250),
            TertiaryAccentColor = Color.FromArgb(167, 139, 250),
            FocusColor = Color.FromArgb(103, 232, 249),
            SoftButtonColor = Color.FromArgb(19, 40, 65),
            SoftButtonHoverColor = Color.FromArgb(27, 53, 84),
            InputBackColor = Color.FromArgb(9, 24, 42),
            TextColor = Color.FromArgb(245, 247, 251),
            MutedTextColor = Color.FromArgb(166, 182, 204),
            StatusBackColor = Color.FromArgb(8, 22, 38),
            SuccessColor = Color.FromArgb(52, 211, 153),
            WarningColor = Color.FromArgb(245, 158, 11),
            DangerColor = Color.FromArgb(251, 113, 133),
            SidebarTextColor = Color.FromArgb(242, 246, 255),
            SidebarMutedTextColor = Color.FromArgb(139, 154, 179),
            SidebarHoverColor = Color.FromArgb(12, 31, 54),
            SidebarSelectedColor = Color.FromArgb(17, 48, 89),
            SidebarBorderColor = Color.FromArgb(27, 61, 101),
            HeroStartColor = Color.FromArgb(4, 40, 57),
            HeroEndColor = Color.FromArgb(57, 32, 115),
            HeroTextColor = Color.FromArgb(248, 250, 255),
            HeroMutedTextColor = Color.FromArgb(182, 196, 222),
            ShadowColor = Color.FromArgb(0, 0, 0),
            DisabledColor = Color.FromArgb(43, 52, 67),
            ProgressTrackColor = Color.FromArgb(36, 47, 66)
        };
    }

    private static ThemePalette CreatePorcelainLightPalette()
    {
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(242, 246, 245),
            SurfaceColor = Color.FromArgb(252, 253, 252),
            SurfaceAltColor = Color.FromArgb(234, 241, 239),
            SidebarColor = Color.FromArgb(17, 47, 45),
            CardColor = Color.FromArgb(255, 255, 255),
            BorderColor = Color.FromArgb(207, 222, 218),
            DividerColor = Color.FromArgb(226, 235, 232),
            PrimaryColor = Color.FromArgb(40, 107, 98),
            PrimaryHoverColor = Color.FromArgb(52, 126, 115),
            PrimaryPressedColor = Color.FromArgb(32, 86, 79),
            AccentColor = Color.FromArgb(78, 143, 132),
            SecondaryAccentColor = Color.FromArgb(115, 151, 164),
            TertiaryAccentColor = Color.FromArgb(194, 164, 104),
            FocusColor = Color.FromArgb(86, 142, 159),
            SoftButtonColor = Color.FromArgb(239, 244, 242),
            SoftButtonHoverColor = Color.FromArgb(227, 236, 233),
            InputBackColor = Color.FromArgb(252, 253, 252),
            TextColor = Color.FromArgb(24, 43, 41),
            MutedTextColor = Color.FromArgb(107, 125, 121),
            StatusBackColor = Color.FromArgb(246, 249, 248),
            SuccessColor = Color.FromArgb(47, 125, 104),
            WarningColor = Color.FromArgb(168, 117, 43),
            DangerColor = Color.FromArgb(185, 80, 76),
            SidebarTextColor = Color.FromArgb(244, 248, 247),
            SidebarMutedTextColor = Color.FromArgb(169, 190, 186),
            SidebarHoverColor = Color.FromArgb(25, 62, 58),
            SidebarSelectedColor = Color.FromArgb(36, 85, 79),
            SidebarBorderColor = Color.FromArgb(62, 110, 104),
            HeroStartColor = Color.FromArgb(23, 75, 70),
            HeroEndColor = Color.FromArgb(73, 111, 122),
            HeroTextColor = Color.FromArgb(248, 251, 250),
            HeroMutedTextColor = Color.FromArgb(207, 222, 221),
            ShadowColor = Color.FromArgb(41, 74, 70),
            DisabledColor = Color.FromArgb(217, 227, 224),
            ProgressTrackColor = Color.FromArgb(221, 231, 228)
        };
    }

    private static ThemePalette CreateNebulaDarkPalette()
    {
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(14, 10, 26),
            SurfaceColor = Color.FromArgb(23, 17, 41),
            SurfaceAltColor = Color.FromArgb(33, 24, 58),
            SidebarColor = Color.FromArgb(11, 7, 22),
            CardColor = Color.FromArgb(26, 19, 48),
            BorderColor = Color.FromArgb(58, 42, 91),
            DividerColor = Color.FromArgb(46, 35, 73),
            PrimaryColor = Color.FromArgb(124, 92, 252),
            PrimaryHoverColor = Color.FromArgb(146, 119, 255),
            PrimaryPressedColor = Color.FromArgb(104, 71, 222),
            AccentColor = Color.FromArgb(192, 132, 252),
            SecondaryAccentColor = Color.FromArgb(244, 114, 182),
            TertiaryAccentColor = Color.FromArgb(34, 211, 238),
            FocusColor = Color.FromArgb(232, 121, 249),
            SoftButtonColor = Color.FromArgb(37, 27, 64),
            SoftButtonHoverColor = Color.FromArgb(51, 35, 84),
            InputBackColor = Color.FromArgb(19, 14, 35),
            TextColor = Color.FromArgb(248, 245, 255),
            MutedTextColor = Color.FromArgb(185, 173, 206),
            StatusBackColor = Color.FromArgb(17, 12, 32),
            SuccessColor = Color.FromArgb(52, 211, 153),
            WarningColor = Color.FromArgb(251, 191, 36),
            DangerColor = Color.FromArgb(251, 113, 133),
            SidebarTextColor = Color.FromArgb(247, 242, 255),
            SidebarMutedTextColor = Color.FromArgb(170, 155, 188),
            SidebarHoverColor = Color.FromArgb(27, 18, 48),
            SidebarSelectedColor = Color.FromArgb(50, 32, 91),
            SidebarBorderColor = Color.FromArgb(75, 51, 123),
            HeroStartColor = Color.FromArgb(45, 20, 92),
            HeroEndColor = Color.FromArgb(111, 29, 91),
            HeroTextColor = Color.FromArgb(251, 248, 255),
            HeroMutedTextColor = Color.FromArgb(213, 200, 232),
            ShadowColor = Color.FromArgb(0, 0, 0),
            DisabledColor = Color.FromArgb(61, 53, 75),
            ProgressTrackColor = Color.FromArgb(50, 42, 67)
        };
    }
    private static ThemePalette CreateAmethystDarkPalette()
    {
        // 紫晶星环 (Amethyst Orbit): restrained near-black ink-violet canvas, neutral obsidian
        // frosted surfaces with crisp hairlines and rich royal-amethyst primary actions.
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(11, 10, 18),
            SurfaceColor = Color.FromArgb(18, 16, 28),
            SurfaceAltColor = Color.FromArgb(25, 22, 38),
            SidebarColor = Color.FromArgb(9, 8, 15),
            CardColor = Color.FromArgb(18, 16, 29),
            BorderColor = Color.FromArgb(44, 40, 62),
            DividerColor = Color.FromArgb(32, 29, 46),
            PrimaryColor = Color.FromArgb(124, 58, 237),
            PrimaryHoverColor = Color.FromArgb(139, 92, 246),
            PrimaryPressedColor = Color.FromArgb(109, 40, 217),
            AccentColor = Color.FromArgb(196, 181, 253),
            SecondaryAccentColor = Color.FromArgb(139, 92, 246),
            TertiaryAccentColor = Color.FromArgb(167, 139, 250),
            FocusColor = Color.FromArgb(196, 181, 253),
            SoftButtonColor = Color.FromArgb(24, 22, 38),
            SoftButtonHoverColor = Color.FromArgb(35, 31, 56),
            InputBackColor = Color.FromArgb(14, 12, 23),
            TextColor = Color.FromArgb(242, 240, 249),
            MutedTextColor = Color.FromArgb(156, 151, 178),
            StatusBackColor = Color.FromArgb(12, 11, 20),
            SuccessColor = Color.FromArgb(110, 231, 183),
            WarningColor = Color.FromArgb(252, 211, 77),
            DangerColor = Color.FromArgb(251, 113, 133),
            SidebarTextColor = Color.FromArgb(242, 240, 249),
            SidebarMutedTextColor = Color.FromArgb(142, 136, 166),
            SidebarHoverColor = Color.FromArgb(19, 17, 31),
            SidebarSelectedColor = Color.FromArgb(25, 20, 44),
            SidebarBorderColor = Color.FromArgb(52, 42, 86),
            HeroStartColor = Color.FromArgb(22, 16, 44),
            HeroEndColor = Color.FromArgb(48, 29, 98),
            HeroTextColor = Color.FromArgb(250, 248, 255),
            HeroMutedTextColor = Color.FromArgb(196, 188, 224),
            ShadowColor = Color.FromArgb(0, 0, 0),
            DisabledColor = Color.FromArgb(48, 44, 62),
            ProgressTrackColor = Color.FromArgb(38, 34, 54)
        };
    }

    private static ThemePalette CreateAmethystLightPalette()
    {
        // 星梦浅色 (Dreamy Starlight Day): soft periwinkle-lavender-sakura sky, dreamy pastel
        // sidebar, translucent lavender-mist frosted cards, and violet-to-rose primary actions.
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(223, 219, 248),
            SurfaceColor = Color.FromArgb(241, 237, 254),
            SurfaceAltColor = Color.FromArgb(234, 228, 252),
            SidebarColor = Color.FromArgb(222, 219, 248),
            CardColor = Color.FromArgb(244, 240, 255),
            BorderColor = Color.FromArgb(206, 196, 242),
            DividerColor = Color.FromArgb(218, 210, 246),
            PrimaryColor = Color.FromArgb(108, 102, 243),
            PrimaryHoverColor = Color.FromArgb(124, 116, 250),
            PrimaryPressedColor = Color.FromArgb(92, 86, 222),
            AccentColor = Color.FromArgb(112, 86, 228),
            SecondaryAccentColor = Color.FromArgb(236, 106, 174),
            TertiaryAccentColor = Color.FromArgb(219, 96, 166),
            FocusColor = Color.FromArgb(139, 92, 246),
            SoftButtonColor = Color.FromArgb(234, 228, 251),
            SoftButtonHoverColor = Color.FromArgb(225, 216, 248),
            InputBackColor = Color.FromArgb(243, 239, 254),
            TextColor = Color.FromArgb(34, 28, 64),
            MutedTextColor = Color.FromArgb(94, 86, 132),
            StatusBackColor = Color.FromArgb(230, 224, 249),
            SuccessColor = Color.FromArgb(5, 150, 105),
            WarningColor = Color.FromArgb(180, 83, 9),
            DangerColor = Color.FromArgb(225, 29, 72),
            SidebarTextColor = Color.FromArgb(34, 28, 64),
            SidebarMutedTextColor = Color.FromArgb(92, 84, 130),
            SidebarHoverColor = Color.FromArgb(230, 225, 251),
            SidebarSelectedColor = Color.FromArgb(245, 241, 255),
            SidebarBorderColor = Color.FromArgb(198, 188, 238),
            HeroStartColor = Color.FromArgb(72, 62, 164),
            HeroEndColor = Color.FromArgb(176, 78, 148),
            HeroTextColor = Color.FromArgb(252, 249, 255),
            HeroMutedTextColor = Color.FromArgb(228, 218, 248),
            ShadowColor = Color.FromArgb(76, 48, 148),
            DisabledColor = Color.FromArgb(216, 212, 236),
            ProgressTrackColor = Color.FromArgb(214, 208, 240)
        };
    }

    private static ThemePalette CreateGalaxyPalette()
    {
        static Color C(int rgb) => Color.FromArgb(255, Color.FromArgb(rgb));
        return new ThemePalette
        {
            FormBackColor = C(0x100D21), SurfaceColor = C(0x1B1732), SurfaceAltColor = C(0x292344),
            SidebarColor = C(0x100E20), CardColor = C(0x201C38),
            BorderColor = C(0x40395E), DividerColor = C(0x393253),
            PrimaryColor = C(0x7644DE), PrimaryHoverColor = C(0x885BED), PrimaryPressedColor = C(0x6135C8),
            AccentColor = C(0xC3AEFF), SecondaryAccentColor = C(0xAA84FF), TertiaryAccentColor = C(0xEC9CE7),
            FocusColor = C(0xCAB2FF), SoftButtonColor = C(0x2F2949), SoftButtonHoverColor = C(0x423665),
            InputBackColor = C(0x19152F), TextColor = C(0xF6F4FF), MutedTextColor = C(0xACA6CA),
            StatusBackColor = C(0x141125), SuccessColor = C(0x74E7C1), WarningColor = C(0xFFD48E),
            DangerColor = C(0xFF879B), SidebarTextColor = C(0xF3EDFF), SidebarMutedTextColor = C(0xB9B4D1),
            SidebarHoverColor = C(0x211D38), SidebarSelectedColor = C(0x35265F),
            SidebarBorderColor = C(0x33294F), HeroStartColor = C(0x251944), HeroEndColor = C(0x512690),
            HeroTextColor = Color.White, HeroMutedTextColor = C(0xD7CAFF), ShadowColor = C(0x080617),
            DisabledColor = C(0x302B47), ProgressTrackColor = C(0x3B3455)
        };
    }

    private static ThemePalette CreatePureWhitePalette()
    {
        // 暖米白 (Soft Warm Ivory Monochrome): eye-soothing warm rice-white canvas and ivory
        // cards derived from the minimalist black-and-white scheme, paired with soft matte
        // warm-graphite primary actions instead of harsh glare white and jet black.
        return new ThemePalette
        {
            FormBackColor = Color.FromArgb(243, 240, 234),
            SurfaceColor = Color.FromArgb(250, 248, 244),
            SurfaceAltColor = Color.FromArgb(246, 243, 238),
            SidebarColor = Color.FromArgb(248, 246, 241),
            CardColor = Color.FromArgb(252, 251, 248),
            BorderColor = Color.FromArgb(230, 226, 218),
            DividerColor = Color.FromArgb(237, 233, 226),
            PrimaryColor = Color.FromArgb(68, 66, 62),
            PrimaryHoverColor = Color.FromArgb(84, 81, 76),
            PrimaryPressedColor = Color.FromArgb(52, 50, 47),
            AccentColor = Color.FromArgb(74, 71, 67),
            SecondaryAccentColor = Color.FromArgb(96, 92, 87),
            TertiaryAccentColor = Color.FromArgb(132, 127, 120),
            FocusColor = Color.FromArgb(118, 113, 106),
            SoftButtonColor = Color.FromArgb(250, 249, 246),
            SoftButtonHoverColor = Color.FromArgb(241, 238, 232),
            InputBackColor = Color.FromArgb(251, 249, 245),
            TextColor = Color.FromArgb(44, 42, 39),
            MutedTextColor = Color.FromArgb(124, 119, 112),
            StatusBackColor = Color.FromArgb(249, 247, 242),
            SuccessColor = Color.FromArgb(56, 152, 116),
            WarningColor = Color.FromArgb(196, 138, 56),
            DangerColor = Color.FromArgb(198, 86, 86),
            SidebarTextColor = Color.FromArgb(44, 42, 39),
            SidebarMutedTextColor = Color.FromArgb(118, 113, 106),
            SidebarHoverColor = Color.FromArgb(242, 239, 233),
            SidebarSelectedColor = Color.FromArgb(236, 232, 224),
            SidebarBorderColor = Color.FromArgb(232, 228, 220),
            HeroStartColor = Color.FromArgb(64, 62, 58),
            HeroEndColor = Color.FromArgb(94, 90, 85),
            HeroTextColor = Color.FromArgb(252, 251, 248),
            HeroMutedTextColor = Color.FromArgb(224, 220, 213),
            ShadowColor = Color.FromArgb(72, 66, 58),
            DisabledColor = Color.FromArgb(230, 226, 219),
            ProgressTrackColor = Color.FromArgb(231, 227, 220),
            IsMinimalLight = true
        };
    }
}

internal static class ThemeStyler
{
    public static bool IsDark(ThemePalette palette) => palette.FormBackColor.GetBrightness() < 0.35F;

    public static void ApplyInput(TextBox textBox, ThemePalette palette)
    {
        textBox.BackColor = palette.InputBackColor;
        textBox.ForeColor = palette.TextColor;
        textBox.BorderStyle = textBox.Parent is ModernInputShell
            ? BorderStyle.None
            : BorderStyle.FixedSingle;
    }

    public static void ApplyInputShell(ModernInputShell shell, ThemePalette palette)
    {
        shell.ApplyPalette(palette);
    }

    public static void ApplyComboBox(ComboBox comboBox, ThemePalette palette)
    {
        comboBox.BackColor = palette.InputBackColor;
        comboBox.ForeColor = palette.TextColor;
        comboBox.FlatStyle = FlatStyle.Flat;
        if (comboBox is ThemedComboBox themed)
        {
            themed.ApplyPalette(palette);
        }
    }

    private static readonly Action<Control, ControlStyles, bool>? ControlSetStyleDelegate =
        CreateControlSetStyleDelegate();

    private static Action<Control, ControlStyles, bool>? CreateControlSetStyleDelegate()
    {
        var method = typeof(Control).GetMethod(
            "SetStyle",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(ControlStyles), typeof(bool)]);
        return method?.CreateDelegate<Action<Control, ControlStyles, bool>>();
    }

    public static void ApplyLabel(Label label, ThemePalette palette, bool muted = false)
    {
        label.ForeColor = muted ? palette.MutedTextColor : palette.TextColor;
        label.BackColor = Color.Transparent;
        try
        {
            ControlSetStyleDelegate?.Invoke(
                label,
                ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer,
                true);
        }
        catch
        {
            // Optional smoothing hint only.
        }
    }

    public static void ApplyPrimaryButton(Button button, ThemePalette palette)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.BackColor = palette.PrimaryColor;
        button.ForeColor = Color.White;
        button.Cursor = Cursors.Hand;
        button.UseMnemonic = false;
        button.FlatAppearance.MouseOverBackColor = palette.PrimaryHoverColor;
        button.FlatAppearance.MouseDownBackColor = palette.PrimaryPressedColor;
        if (button is ModernButton modern)
        {
            modern.BaseBackColor = palette.PrimaryColor;
            modern.HoverBackColor = palette.PrimaryHoverColor;
            modern.PressedBackColor = palette.PrimaryPressedColor;
            modern.BorderColor = Color.FromArgb(
                112,
                UiDesign.Blend(palette.PrimaryColor, Color.White, 0.48F));
            modern.GradientBackColor = Color.FromArgb(118, palette.SecondaryAccentColor);
            modern.ShadowColor = Color.FromArgb(
                IsDark(palette) ? 86 : 42,
                UiDesign.Blend(palette.PrimaryColor, palette.ShadowColor, 0.22F));
            modern.TextColor = Color.White;
            modern.UseSurfaceSheen = true;
            modern.DisabledBackColor = UiDesign.Blend(palette.DisabledColor, palette.FormBackColor, 0.25F);
            modern.DisabledTextColor = UiDesign.Blend(palette.MutedTextColor, palette.FormBackColor, 0.35F);
            modern.FocusColor = Color.FromArgb(190, palette.AccentColor);
            modern.Invalidate();
        }
    }

    public static void ApplySoftButton(Button button, ThemePalette palette)
    {
        var dark = IsDark(palette);
        var pureWhite = palette.IsMinimalLight;
        var softBase = pureWhite
            ? Color.FromArgb(250, 249, 246)
            : UiDesign.Blend(
                palette.SoftButtonColor,
                palette.PrimaryColor,
                dark ? 0.08F : 0.035F);
        var softHover = pureWhite
            ? Color.FromArgb(241, 238, 232)
            : UiDesign.Blend(
                palette.SoftButtonHoverColor,
                palette.PrimaryColor,
                dark ? 0.16F : 0.14F);
        var softPressed = pureWhite
            ? Color.FromArgb(232, 228, 220)
            : UiDesign.Blend(softHover, palette.PrimaryColor, 0.16F);
        var borderColor = pureWhite
            ? Color.FromArgb(223, 219, 211)
            : UiDesign.Blend(palette.BorderColor, palette.PrimaryColor, 0.26F);
        var textColor = pureWhite
            ? Color.FromArgb(58, 55, 51)
            : palette.TextColor;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = borderColor;
        button.BackColor = softBase;
        button.ForeColor = textColor;
        button.Cursor = Cursors.Hand;
        button.UseMnemonic = false;
        button.FlatAppearance.MouseOverBackColor = softHover;
        button.FlatAppearance.MouseDownBackColor = softPressed;
        if (button is ModernButton modern)
        {
            modern.BaseBackColor = softBase;
            modern.HoverBackColor = softHover;
            modern.PressedBackColor = softPressed;
            modern.BorderColor = pureWhite
                ? borderColor
                : UiDesign.Blend(palette.BorderColor, palette.PrimaryColor, 0.28F);
            modern.GradientBackColor = pureWhite
                ? Color.Transparent
                : Color.FromArgb(
                    dark ? 34 : 44,
                    palette.SecondaryAccentColor);
            modern.ShadowColor = pureWhite
                ? Color.FromArgb(12, 72, 66, 58)
                : Color.FromArgb(
                    dark ? 50 : 24,
                    UiDesign.Blend(palette.ShadowColor, palette.PrimaryColor, 0.14F));
            modern.TextColor = textColor;
            modern.UseSurfaceSheen = !pureWhite;
            modern.DisabledBackColor = UiDesign.Blend(palette.DisabledColor, palette.FormBackColor, 0.3F);
            modern.DisabledTextColor = UiDesign.Blend(palette.MutedTextColor, palette.FormBackColor, 0.35F);
            modern.FocusColor = palette.FocusColor;
            modern.Invalidate();
        }
    }

    public static void ApplyDialog(Form form, ThemePalette palette)
    {
        form.BackColor = palette.SurfaceColor;
        form.ForeColor = palette.TextColor;
        form.HandleCreated += (_, _) => NativeWindowTheme.Apply(form, IsDark(palette));
        if (form.IsHandleCreated)
        {
            NativeWindowTheme.Apply(form, IsDark(palette));
        }
    }
}
