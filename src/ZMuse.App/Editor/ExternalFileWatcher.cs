using System.IO;
using System.Security.Cryptography;
using System.Windows.Threading;

namespace ZMuse.App.Editor;

/// <summary>
/// 外部プロセスによる現在編集中のファイルの変更を監視し、
/// デバウンス・自己保存除外・内容ハッシュ比較を行うヘルパークラス。
/// </summary>
public sealed class ExternalFileWatcher : IDisposable
{
    /// <summary>
    /// ファイルの状態スナップショット（更新日時・サイズ・SHA256ハッシュ）。
    /// </summary>
    public sealed record FileSnapshot(DateTime LastWriteTimeUtc, long Length, byte[] ContentHash);

    private const int DebounceMilliseconds = 250;
    private const int MaxReadRetries = 5;
    private const int ReadRetryDelayMilliseconds = 50;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounceTimer;
    private readonly object _watcherLock = new();

    private FileSystemWatcher? _watcher;
    private string _watchedFilePath = string.Empty;
    private FileSnapshot? _lastSnapshot;
    private volatile bool _suppressEvents;
    private volatile bool _disposed;

    /// <summary>
    /// 外部プロセスによる変更イベントをデバウンス後に UI スレッドで通知するイベント。
    /// </summary>
    public event EventHandler? FileChanged;

    /// <summary>
    /// 指定された UI ディスパッチャを用いて監視オブジェクトを初期化する。
    /// </summary>
    public ExternalFileWatcher(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _debounceTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(DebounceMilliseconds)
        };
        _debounceTimer.Tick += OnDebounceTimerTick;
    }

    /// <summary>
    /// 指定したファイルの監視を開始し、初期スナップショットを記録する。
    /// </summary>
    public void Watch(string fullPath, byte[] initialBytes)
    {
        if (_disposed) return;

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(fullPath);
        }
        catch
        {
            Stop();
            return;
        }

        // 先に既存ウォッチャーを停止して切り替える
        StopInternal(clearPathAndSnapshot: false);

        lock (_watcherLock)
        {
            _watchedFilePath = normalizedPath;
            _lastSnapshot = CreateSnapshot(normalizedPath, initialBytes);
            CreateAndStartWatcher_NoLock(normalizedPath);
        }
    }

    /// <summary>
    /// 自身によるファイル書き込み開始前に呼び出し、自己保存による誤検知を抑止する。
    /// </summary>
    public void BeginInternalWrite()
    {
        _suppressEvents = true;
        StopDebounceTimer();
    }

    /// <summary>
    /// 自身によるファイル書き込み終了後に呼び出し、監視状態とスナップショットを最新化する。
    /// 書き込み失敗時は writtenBytes に null を渡すこと。
    /// </summary>
    public void EndInternalWrite(string fullPath, byte[]? writtenBytes)
    {
        try
        {
            if (_disposed || writtenBytes == null) return;

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(fullPath);
            }
            catch
            {
                return;
            }

            bool pathChanged;
            lock (_watcherLock)
            {
                pathChanged = !string.Equals(_watchedFilePath, normalizedPath, StringComparison.OrdinalIgnoreCase)
                              || _watcher == null;
                if (!pathChanged)
                {
                    _lastSnapshot = CreateSnapshot(normalizedPath, writtenBytes);
                }
            }

            if (pathChanged)
            {
                Watch(normalizedPath, writtenBytes);
            }
        }
        finally
        {
            StopDebounceTimer();
            _suppressEvents = false;
        }
    }

    /// <summary>
    /// ディスク上のファイルが記録済みスナップショットから実質的に変更されているかを確認する。
    /// 内容ハッシュが同一の場合はタイムスタンプとサイズのみ更新して false を返す。
    /// </summary>
    public bool TryCheckExternalChange(out byte[]? newBytes, out FileSnapshot? newSnapshot)
    {
        newBytes = null;
        newSnapshot = null;

        string path;
        FileSnapshot? last;
        lock (_watcherLock)
        {
            path = _watchedFilePath;
            last = _lastSnapshot;
        }

        if (_disposed || string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return false;
        }

        DateTime lastWriteUtc;
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            lastWriteUtc = info.LastWriteTimeUtc;
            length = info.Length;
        }
        catch
        {
            return false;
        }

        // 更新日時とサイズの両方が一致していればファイル読み込みを省略する
        if (last != null && last.LastWriteTimeUtc == lastWriteUtc && last.Length == length)
        {
            return false;
        }

        // 書き込み途中のロックに備えて短時間リトライしながら読み込む
        if (!TryReadAllBytesWithRetry(path, out byte[] bytes))
        {
            return false;
        }

        // 読み込み直後のメタデータをスナップショットに記録して整合性を保つ
        try
        {
            var afterInfo = new FileInfo(path);
            if (afterInfo.Exists)
            {
                lastWriteUtc = afterInfo.LastWriteTimeUtc;
                length = afterInfo.Length;
            }
        }
        catch
        {
            // 取得失敗時は読み込み前の値をそのまま使用する
        }

        byte[] hash = SHA256.HashData(bytes);
        if (last != null && last.ContentHash.AsSpan().SequenceEqual(hash))
        {
            // タイムスタンプのみ変化して内容が同一の場合は無変更扱いとし、スナップショットだけ更新する
            lock (_watcherLock)
            {
                if (string.Equals(_watchedFilePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _lastSnapshot = new FileSnapshot(lastWriteUtc, length, hash);
                }
            }
            return false;
        }

        newBytes = bytes;
        newSnapshot = new FileSnapshot(lastWriteUtc, length, hash);
        return true;
    }

    /// <summary>
    /// 指定したスナップショットを現在の確認済み状態として確定する。
    /// 再読み込み完了時および確認ダイアログで「いいえ」を選択したときに呼び出す。
    /// </summary>
    public void AcceptSnapshot(FileSnapshot snapshot)
    {
        if (snapshot == null) return;
        lock (_watcherLock)
        {
            _lastSnapshot = snapshot;
        }
    }

    /// <summary>
    /// 監視を停止し、保持している監視パスとスナップショットをクリアする。
    /// </summary>
    public void Stop()
    {
        StopInternal(clearPathAndSnapshot: true);
    }

    /// <summary>
    /// 監視リソースを破棄する。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Tick -= OnDebounceTimerTick;
        Stop();
    }

    private void StopInternal(bool clearPathAndSnapshot)
    {
        StopDebounceTimer();

        FileSystemWatcher? oldWatcher;
        lock (_watcherLock)
        {
            oldWatcher = _watcher;
            _watcher = null;
            if (clearPathAndSnapshot)
            {
                _watchedFilePath = string.Empty;
                _lastSnapshot = null;
            }
        }

        DisposeWatcher(oldWatcher);
    }

    private void CreateAndStartWatcher_NoLock(string normalizedPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(normalizedPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return;
            }

            // 外部エディタのアトミック保存（一時ファイル作成→リネーム）も検知するためディレクトリ全体を監視する
            var watcher = new FileSystemWatcher(dir)
            {
                Filter = "*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite
                               | NotifyFilters.FileName
                               | NotifyFilters.Size
                               | NotifyFilters.CreationTime
            };
            watcher.Changed += OnWatcherEvent;
            watcher.Created += OnWatcherEvent;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            // 権限不足やネットワーク切断等で監視を開始できなくてもエディタ動作は継続する
            _watcher = null;
        }
    }

    private void DisposeWatcher(FileSystemWatcher? watcher)
    {
        if (watcher == null) return;
        try
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnWatcherEvent;
            watcher.Created -= OnWatcherEvent;
            watcher.Renamed -= OnWatcherRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        catch
        {
            // 破棄時の例外は無視する
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed || _suppressEvents) return;
        if (!IsWatchedPath(e.FullPath)) return;
        ScheduleDebounce();
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (_disposed || _suppressEvents) return;
        // リネーム先が監視対象パスと一致した場合（アトミック保存）に反応する
        if (!IsWatchedPath(e.FullPath)) return;
        ScheduleDebounce();
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (_disposed) return;

        // バッファオーバーフロー等で監視が止まる可能性があるためウォッチャーを再構築し、念のため再チェックを予約する
        FileSystemWatcher? oldWatcher = null;
        lock (_watcherLock)
        {
            if (string.IsNullOrEmpty(_watchedFilePath)) return;
            oldWatcher = _watcher;
            _watcher = null;
            CreateAndStartWatcher_NoLock(_watchedFilePath);
        }
        DisposeWatcher(oldWatcher);

        if (!_suppressEvents)
        {
            ScheduleDebounce();
        }
    }

    private bool IsWatchedPath(string candidatePath)
    {
        string target;
        lock (_watcherLock)
        {
            target = _watchedFilePath;
        }
        if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(candidatePath))
        {
            return false;
        }

        try
        {
            string normalizedCandidate = Path.GetFullPath(candidatePath);
            return string.Equals(normalizedCandidate, target, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleDebounce()
    {
        if (_disposed || _suppressEvents) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _suppressEvents) return;
            _debounceTimer.Stop();
            _debounceTimer.Start();
        });
    }

    private void StopDebounceTimer()
    {
        if (_dispatcher.CheckAccess())
        {
            _debounceTimer.Stop();
        }
        else
        {
            _dispatcher.BeginInvoke(() => _debounceTimer.Stop());
        }
    }

    private void OnDebounceTimerTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        if (_disposed || _suppressEvents) return;
        FileChanged?.Invoke(this, EventArgs.Empty);
    }

    private static FileSnapshot CreateSnapshot(string normalizedPath, byte[] bytes)
    {
        DateTime lastWriteUtc = DateTime.MinValue;
        long length = bytes.LongLength;
        try
        {
            var info = new FileInfo(normalizedPath);
            if (info.Exists)
            {
                lastWriteUtc = info.LastWriteTimeUtc;
                length = info.Length;
            }
        }
        catch
        {
            // 取得失敗時はバイト列長と最小日時で記録し、次回チェック時に比較されるようにする
        }

        return new FileSnapshot(lastWriteUtc, length, SHA256.HashData(bytes));
    }

    private static bool TryReadAllBytesWithRetry(string path, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        for (int attempt = 0; attempt < MaxReadRetries; attempt++)
        {
            try
            {
                // 他プロセスが書き込みハンドルを開いたままでも読めるよう共有フラグを広く許可する
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                bytes = ms.ToArray();
                return true;
            }
            catch (IOException)
            {
                if (attempt + 1 >= MaxReadRetries) return false;
                Thread.Sleep(ReadRetryDelayMilliseconds);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }
}
