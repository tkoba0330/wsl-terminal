using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WslDevTools.Core.Configs;

/// <summary>
/// WSL Dev Tools の永続化されるユーザー設定。
/// 保存先: <c>%LOCALAPPDATA%\WslDevTools\settings.json</c>。
/// </summary>
public sealed class AppSettings
{
    /// <summary>
    /// 起動時に自動で Windows hosts ファイルを同期するか。true の場合、最初の DistroStatusPoller
    /// 更新を受けてから (= 各 distro の IPv4 が判明してから) Broker 経由で hosts 書き換えを流す。
    /// 既定 false (ユーザーが明示的にオプトインするまで UAC を出さない)。
    /// </summary>
    public bool AutoSyncHostsOnStartup { get; set; } = false;

    /// <summary>
    /// PAT が「期限間近」と判定される閾値 (日数)。残日数 &lt; この値 で警告。0 以下や Expired は別扱い。
    /// 既定 14 (= 2 週間)。範囲 1..90 を UI 側で強制する想定。
    /// </summary>
    public int PatWarningThresholdDays { get; set; } = 14;

    /// <summary>
    /// distro の Revoke (撤去) ボタンを Distros パネルに表示するか。
    /// 既定 false: 誤操作で WSL distro を吹き飛ばすのを防ぐため、
    /// 明示的に有効化したユーザーにのみボタンを露出する。
    /// </summary>
    public bool EnableDistroRevoke { get; set; } = false;

    /// <summary>
    /// WSL 管理のルートディレクトリ。distro の vhdx 格納先として使う:
    /// <list type="bullet">
    ///   <item><c>&lt;root&gt;\&lt;DistroName&gt;\ext4.vhdx</c> (新規 distro 作成先)</item>
    /// </list>
    /// 既定 <c>C:\wsl</c>。
    /// </summary>
    public string WslRootDirectory { get; set; } = @"C:\wsl";

    /// <summary>
    /// scripts/ (distros.config.psd1, wsldev-port, init-distro.sh など) の絶対パス。
    /// 空文字なら App.exe の親ディレクトリから scripts/ を自動検出する。
    /// (release repo を任意パスに clone した場合のためのオーバーライド用)
    /// </summary>
    public string ScriptsDirectory { get; set; } = string.Empty;
}

/// <summary>
/// <see cref="AppSettings.WslRootDirectory"/> から各種パスを派生させるユーティリティ。
/// 拡張子付きの完全なパス文字列を返すので、利用側で <c>Path.Combine</c> をする必要がない。
/// </summary>
public static class AppSettingsPaths
{
    public const string DefaultWslRoot = @"C:\wsl";

    public static string ResolveWslRoot(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.WslRootDirectory)
            ? DefaultWslRoot
            : settings.WslRootDirectory;

    /// <summary>
    /// scripts/ ディレクトリの解決。優先順位:
    ///   1. settings.ScriptsDirectory が指定されていればそれを使う (任意パス上書き)
    ///   2. App.exe の親 (場合により親の親まで遡る) に scripts/ があれば auto-detect
    ///      → release repo を clone した場合と、source repo の bin/Debug/... 配置の両方を吸収
    ///   3. 上記いずれも見つからなければ legacy 規約 (&lt;WslRoot&gt;\scripts) にフォールバック
    /// </summary>
    public static string ScriptsDir(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ScriptsDirectory))
            return settings.ScriptsDirectory;

        // App.exe の親から scripts/ を探す (最大 6 階層遡る = bin/Debug/net10.0-windows までを想定)
        var dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            var candidate = Path.Combine(dir, "scripts");
            if (Directory.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        // legacy fallback: 旧仕様の "WslRoot 配下に scripts" 規約
        return Path.Combine(ResolveWslRoot(settings), "scripts");
    }

    public static string DistrosConfigPath(AppSettings settings) => Path.Combine(ScriptsDir(settings), "distros.config.psd1");
    public static string GitHubConfigPath(AppSettings settings)  => Path.Combine(ScriptsDir(settings), "github.config.psd1");
    public static string TokenStatePath(AppSettings settings)    => Path.Combine(ScriptsDir(settings), ".gh-tokens.state.json");
    public static string RootfsCacheDir(AppSettings settings)    => Path.Combine(ScriptsDir(settings), ".cache");
}

public interface IAppSettingsStore
{
    /// <summary>
    /// 現在の設定を読み込む。ファイルが無ければ既定値を返す。
    /// </summary>
    Task<AppSettings> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// 設定を保存する。ディレクトリは必要に応じて作成する。
    /// </summary>
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
}

public sealed class AppSettingsStore : IAppSettingsStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented        = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder              = System.Text.Encodings.Web.JavaScriptEncoder
                                   .UnsafeRelaxedJsonEscaping,
    };

    public AppSettingsStore(string? filePath = null)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            _filePath = filePath;
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(localAppData, "WslDevTools");
        _filePath = Path.Combine(dir, "settings.json");
    }

    /// <summary>テスト / 設定 UI から保存先パスを参照したいとき用。</summary>
    public string FilePath => _filePath;

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_filePath)) return new AppSettings();

        string raw;
        try
        {
            raw = await File.ReadAllTextAsync(_filePath, ct);
        }
        catch (IOException)
        {
            return new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(raw)) return new AppSettings();

        try
        {
            return JsonSerializer.Deserialize<AppSettings>(raw, ReadOptions) ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _gate.WaitAsync(ct);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(settings, WriteOptions);

            // tmp -> File.Move でアトミック置換
            var tmp = _filePath + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            await using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                await sw.WriteAsync(json);
                await sw.FlushAsync(ct);
            }

            File.Move(tmp, _filePath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
