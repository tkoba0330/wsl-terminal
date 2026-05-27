using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WslDevTools.Core.Configs;
using WslDevTools.Core.Logging;
using WslDevTools.Core.Wsl;

namespace WslDevTools.App.ViewModels;

public partial class CreateDistroViewModel : ObservableObject
{
    private static readonly Regex NameRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$", RegexOptions.Compiled);
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    private const string LogSource = "Create";

    private readonly IDistrosConfigStore _config;
    private readonly IWslCli _wsl;
    private readonly IDistroCreator _creator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IAppLog _log;

    [ObservableProperty] private string name = string.Empty;
    [ObservableProperty] private string targetSystem = string.Empty;
    [ObservableProperty] private string purpose = string.Empty;
    [ObservableProperty] private string repository = string.Empty;

    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private string statusText = "Ready";
    [ObservableProperty] private string logText = string.Empty;
    [ObservableProperty] private string? validationError;

    /// <summary>Create が成功したら true。呼び出し側 (Window) は閉じてリロードに使う。</summary>
    [ObservableProperty] private bool wasCreated;

    private CancellationTokenSource? _cts;
    private readonly StringBuilder _logBuffer = new();

    public CreateDistroViewModel(
        IDistrosConfigStore config,
        IWslCli wsl,
        IDistroCreator creator,
        IAppSettingsStore settingsStore,
        IAppLog log)
    {
        _config        = config;
        _wsl           = wsl;
        _creator       = creator;
        _settingsStore = settingsStore;
        _log           = log;
    }

    /// <summary>
    /// View からウィンドウ表示時に呼ぶ。Phase 5 移行後は HostPortOffset を持たないので
    /// 単に config を 1 度読んでキャッシュ済みにするだけ (バリデーション時の名前重複チェック用)。
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            await _config.LoadAsync(ct);
        }
        catch (Exception ex)
        {
            StatusText = "初期化失敗: " + ex.Message;
        }
    }

    /// <summary>
    /// Recreate フローから既存 DistroDefinition を渡して pre-fill する。
    /// 名前 / TargetSystem / Purpose / Repository を上書きする。
    /// </summary>
    public void PrefillFromDefinition(DistroDefinition def)
    {
        Name         = def.Name;
        TargetSystem = def.TargetSystem;
        Purpose      = def.Purpose;
        Repository   = def.Repository ?? string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        if (IsRunning) return;

        ValidationError = null;
        var error = await ValidateAsync();
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        IsRunning = true;
        WasCreated = false;
        _logBuffer.Clear();
        LogText = string.Empty;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        // Update command states
        CreateCommand.NotifyCanExecuteChanged();
        CancelRunCommand.NotifyCanExecuteChanged();

        // ロールバック用に「何を作ったか」を追跡する。
        // どちらの flag も「ここを越えたら作成された可能性あり」を意味する (best-effort)。
        var def = BuildDefinition();
        var creatorStarted = false;
        var configAppended = false;

        try
        {
            StatusText = "Validating...";
            AppendLog($"[App] validating input '{Name}'");

            // 注: distros.config.psd1 への追記は New-DevDistro.ps1 成功後に行う (Phase 7+ 仕様)。
            // 理由は、import 完了後・init 完了前にユーザーがキャンセル / エラー発生した場合に
            // config だけが残るのを防ぐため。なお New-DevDistro.ps1 内のバリデーション (_Validate-DistrosConfig)
            // は entry を要求するため、暫定追記 → スクリプト成功確認 → 失敗時 revert という流れにする。
            StatusText = "Updating distros.config.psd1 (provisional)...";
            AppendLog("[App] appending entry to distros.config.psd1 (will revert on failure)");
            await _config.AppendDistroAsync(def, ct);
            configAppended = true;
            AppendLog("[App] distros.config.psd1 updated and re-validated");

            StatusText = "Running New-DevDistro.ps1...";
            AppendLog("[App] launching New-DevDistro.ps1 -Name " + def.Name);
            creatorStarted = true;
            await _creator.CreateAsync(def.Name, OnCreatorLine, ct);
            AppendLog("[App] New-DevDistro.ps1 completed");

            StatusText = "Done";
            AppendLog("[App] completed successfully");
            WasCreated = true;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled — rolling back...";
            AppendLog("[App] cancelled by user");
            await TryRollbackAsync(def.Name, creatorStarted, configAppended);
            StatusText = "Cancelled (rolled back)";
        }
        catch (Exception ex)
        {
            StatusText = "Error — rolling back: " + ex.Message;
            AppendLog("[App][ERROR] " + ex);
            await TryRollbackAsync(def.Name, creatorStarted, configAppended);
            StatusText = "Error (rolled back): " + ex.Message;
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            CreateCommand.NotifyCanExecuteChanged();
            CancelRunCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>
    /// Create 失敗 / キャンセル時に、Create フローで作られた可能性のあるすべての副作用を
    /// 巻き戻す。best-effort: 各ステップは独立して try/catch するため、1 つ失敗しても次が走る。
    /// </summary>
    private async Task TryRollbackAsync(string distroName, bool creatorStarted, bool configAppended)
    {
        AppendLog($"[App][rollback] starting cleanup for '{distroName}' (creatorStarted={creatorStarted}, configAppended={configAppended})");

        // 1. WSL の unregister (creator が起動していた場合のみ)。
        //    `wsl --unregister` は admin 不要、distro が未登録なら exit 非 0 だが exception 化しないので
        //    そのまま投げる。terminate も先に行う (動作中だと unregister が失敗するケースを潰す)。
        if (creatorStarted)
        {
            try
            {
                AppendLog($"[App][rollback] wsl --unregister {distroName} (best effort)");
                await _wsl.UnregisterAsync(distroName);
                AppendLog($"[App][rollback]   unregister: ok");
            }
            catch (Exception ex)
            {
                AppendLog($"[App][rollback]   unregister: {ex.Message}");
            }
        }

        // 2. C:\wsl\<name>\ ディレクトリの削除 (vhdx 残骸対策)。
        //    wsl --unregister が成功していれば vhdx 自体は消えるが、ディレクトリ自体は残ることがある。
        //    また unregister 前に import が中断していると vhdx が残ることもある。
        if (creatorStarted)
        {
            try
            {
                var settings = await _settingsStore.LoadAsync();
                var wslRoot = AppSettingsPaths.ResolveWslRoot(settings);
                var distroDir = Path.Combine(wslRoot, distroName);
                if (Directory.Exists(distroDir))
                {
                    AppendLog($"[App][rollback] delete dir {distroDir}");
                    Directory.Delete(distroDir, recursive: true);
                    AppendLog($"[App][rollback]   dir delete: ok");
                }
                else
                {
                    AppendLog($"[App][rollback]   dir delete: skipped (not present)");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[App][rollback]   dir delete: {ex.Message}");
            }
        }

        // 3. distros.config.psd1 から entry を削除 (provisional append の revert)。
        if (configAppended)
        {
            try
            {
                AppendLog("[App][rollback] revert distros.config.psd1 entry");
                var removed = await _config.RemoveDistroAsync(distroName);
                AppendLog(removed
                    ? "[App][rollback]   config revert: removed"
                    : "[App][rollback]   config revert: skipped (entry not found)");
            }
            catch (Exception ex)
            {
                AppendLog($"[App][rollback]   config revert: {ex.Message}");
            }
        }

        AppendLog("[App][rollback] complete");
    }

    private bool CanCreate() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanCancelRun))]
    private void CancelRun()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
    }

    private bool CanCancelRun() => IsRunning;

    private DistroDefinition BuildDefinition() =>
        new(
            Name:         Name.Trim(),
            TargetSystem: TargetSystem.Trim(),
            Purpose:      Purpose.Trim(),
            Repository:   string.IsNullOrWhiteSpace(Repository) ? null : Repository.Trim());

    private async Task<string?> ValidateAsync()
    {
        if (string.IsNullOrWhiteSpace(Name))
            return "Name は必須です。";
        var trimmedName = Name.Trim();
        if (!NameRegex.IsMatch(trimmedName))
            return "Name は半角英数 + '.' '-' '_' のみ、先頭は英数で 63 文字以内にしてください。";
        if (trimmedName.IndexOfAny(InvalidNameChars) >= 0)
            return "Name に Windows ファイル名禁止文字が含まれています。";

        if (string.IsNullOrWhiteSpace(TargetSystem))
            return "TargetSystem は必須です。";
        if (string.IsNullOrWhiteSpace(Purpose))
            return "Purpose は必須です。";

        // 既存 config との名前衝突チェック
        try
        {
            var existing = await _config.LoadAsync();
            foreach (var d in existing)
            {
                if (string.Equals(d.Name, trimmedName, StringComparison.OrdinalIgnoreCase))
                    return $"Name '{trimmedName}' は既に distros.config.psd1 に定義されています。";
            }
        }
        catch (Exception ex)
        {
            return "既存 config の読み込みに失敗: " + ex.Message;
        }

        try
        {
            var wslList = await _wsl.ListDistrosAsync();
            if (wslList.Any(d => string.Equals(d.Name, trimmedName, StringComparison.OrdinalIgnoreCase)))
                return $"WSL に '{trimmedName}' が既に登録されています。";
        }
        catch (Exception ex)
        {
            // WSL CLI が無い環境では ignore したいが、Phase 2b ではエラー表示する
            return "WSL 一覧の取得に失敗: " + ex.Message;
        }

        return null;
    }

    private void OnCreatorLine(string line)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) { AppendLog(line); return; }
        if (dispatcher.CheckAccess()) AppendLog(line);
        else dispatcher.BeginInvoke(new Action(() => AppendLog(line)));
    }

    private void AppendLog(string line)
    {
        _logBuffer.AppendLine(line);
        // ObservableProperty 経由で UI 更新
        LogText = _logBuffer.ToString();

        // IAppLog (= file log + Logs panel) にも流す。ダイアログを閉じた後でも
        // %LocalAppData%\WslDevTools\logs\app-YYYYMMDD.log で参照できるようにする。
        // 「[stderr] 」prefix の行は Warning レベルで記録する。
        if (line.StartsWith("[stderr] ", StringComparison.Ordinal))
        {
            _log.Warning(LogSource, line.Substring("[stderr] ".Length));
        }
        else
        {
            _log.Info(LogSource, line);
        }
    }
}
