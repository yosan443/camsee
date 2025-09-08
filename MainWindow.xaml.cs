using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Collections.ObjectModel;
using Xabe.FFmpeg;
using System.Threading.Tasks;
using System.IO;
using LibVLCSharp.Shared;
using System.Net.Sockets;
using System.Threading;
using System.Linq;

// Windows Forms との名前空間競合を回避
using WpfPanel = System.Windows.Controls.Panel;
using WpfMessageBox = System.Windows.MessageBox;

namespace Camsee;

public class Camera
{
    public string? Ip { get; set; }
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? Status { get; set; }
    // 表示用 RTSP URL
    public string? DisplayRtspUrl { get; set; }
    // 録画用 RTSP URL（表示と異なる場合がある）
    public string? RecordRtspUrl { get; set; }
    public string? Nickname { get; set; }
}

// シンプルなアスペクト比コンテナ（子を指定したアスペクト比に合わせて測定・配置する）
public class AspectRatioContainer : Decorator
{
    public double AspectRatio { get; set; } = 16.0 / 9.0; // width / height

    protected override System.Windows.Size MeasureOverride(System.Windows.Size constraint)
    {
        if (Child == null) return new System.Windows.Size();

        double maxW = constraint.Width;
        double maxH = constraint.Height;
        if (double.IsInfinity(maxW) && double.IsInfinity(maxH))
        {
            // 無制限なら標準サイズを使う
            maxW = 320;
            maxH = maxW / AspectRatio;
        }

        // 幅優先でサイズを決定し、高さはアスペクト比から算出
        double w = maxW;
        double h = w / AspectRatio;
        if (h > maxH)
        {
            h = maxH;
            w = h * AspectRatio;
        }

        var desired = new System.Windows.Size(w, h);
        Child.Measure(desired);
        return desired;
    }

    protected override System.Windows.Size ArrangeOverride(System.Windows.Size arrangeSize)
    {
        if (Child == null) return arrangeSize;

        double containerW = arrangeSize.Width;
        double containerH = arrangeSize.Height;
        double targetW = containerW;
        double targetH = targetW / AspectRatio;
        if (targetH > containerH)
        {
            targetH = containerH;
            targetW = targetH * AspectRatio;
        }

        double offsetX = (containerW - targetW) / 2;
        double offsetY = (containerH - targetH) / 2;

        var rect = new Rect(offsetX, offsetY, targetW, targetH);
        Child.Arrange(rect);
        return arrangeSize;
    }
}

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public ObservableCollection<Camera> Cameras { get; set; } = new();
    private LibVLC? _libVLC;
    // MediaPlayer / Media を保持して GC を防ぐ
    private readonly System.Collections.Generic.List<LibVLCSharp.Shared.MediaPlayer> _mediaPlayers = new();
    private readonly System.Collections.Generic.List<LibVLCSharp.Shared.Media> _medias = new();
    // Camera -> VideoView マップ
    private readonly System.Collections.Generic.Dictionary<Camera, LibVLCSharp.WPF.VideoView> _videoViews = new();
    // 録画用のキャンセルトークン（カメラごと）
    private readonly System.Collections.Generic.Dictionary<Camera, System.Threading.CancellationTokenSource> _recordingCts = new();
    // 全カメラ同時録画コーディネータ用 CTS
    private System.Threading.CancellationTokenSource? _globalRecordingCts;
    // 表示モード用タイマー
    private System.Windows.Threading.DispatcherTimer? _modeTimer;
    private int _modeIndex = 0; // 0: 1.5台グリッド, 1-5: individual camera 1..5
    
    // 日付変更監視用タイマー
    private System.Windows.Threading.DispatcherTimer? _dateChangeTimer;
    private DateTime _currentDate;
    
    // 設定（アプリ起動時に設定ファイルから読み込み）
    private string _recordingsBaseDirectory = @"C:\Users\kamik\Downloads\CameraRecordings";
    private int _maxFilesPerFolder = 3;
    
    // Intel N100 + 16GB RAM最適化設定
    private const int MaxConcurrentThreads = 6; // 4コア+余裕を持たせて6スレッド
    private const int MemoryBufferSizeMB = 512; // 大容量メモリバッファ（512MB）
    private const int PreallocationSizeMB = 1024; // 事前割り当てメモリ（1GB）
    public MainWindow()
    {
        InitializeComponent();
    // 表示はカメラ画面のみ。カメラリスト等の UI は削除済み
    // ニックネームオーバーレイを最前面にし、マウスイベントを透過する
    try
    {
        if (NicknameOverlay != null)
        {
            WpfPanel.SetZIndex(NicknameOverlay, 10000);
            NicknameOverlay.IsHitTestVisible = false;
            NicknameOverlay.Visibility = Visibility.Collapsed; // 初期は非表示
        }
        
        // 設定ボタンを最前面に確実に配置
        if (SettingsButton != null)
        {
            WpfPanel.SetZIndex(SettingsButton, 99999);
            SettingsButton.IsHitTestVisible = true; // クリック可能にする
        }
    }
    catch { }
        // Intel N100向けマルチスレッド・パフォーマンス最適化（4コア4スレッド）
        System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High;
        
        // スレッドプール最適化（Intel N100の4コア4スレッド活用）
        ThreadPool.SetMinThreads(4, 4);   // Worker threads, I/O completion threads
        ThreadPool.SetMaxThreads(8, 8);   // 最大スレッド数（物理コア数の2倍程度）
        
        // GC最適化（メモリ効率向上）
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        
        // 設定ファイルから設定を読み込み
        LoadSettings();
        
        // 録画ディレクトリの検証
        ValidateRecordingDirectory();
        
        // Intel N100 + 16GB RAM 最適化設定
        OptimizeForIntelN100With16GB();
        
        // 非同期で外部ライブラリを初期化し、その後カメラを自動初期化
        _ = InitializeAndAutoConnectAsync();
        this.Closing += MainWindow_Closing;
    }

    private void LoadSettings()
    {
        try
        {
            var settings = AppSettings.Load();
            _recordingsBaseDirectory = settings.RecordingDirectory;
            _maxFilesPerFolder = settings.MaxFiles;
            System.Diagnostics.Debug.WriteLine($"Settings loaded: Directory={_recordingsBaseDirectory}, MaxFiles={_maxFilesPerFolder}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load settings: {ex}");
            // デフォルト値を使用
        }
    }

    // Intel N100 + 16GB RAM環境向け最適化
    private void OptimizeForIntelN100With16GB()
    {
        try
        {
            // ThreadPool設定: 4コア4スレッドに最適化、メモリ豊富な環境向け
            ThreadPool.SetMinThreads(MaxConcurrentThreads, MaxConcurrentThreads);
            ThreadPool.SetMaxThreads(MaxConcurrentThreads * 2, MaxConcurrentThreads * 2);
            
            // .NET GC設定: 大容量メモリ活用
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            
            // 事前メモリ割り当て（1GB）: メモリ断片化防止
            var preallocation = new byte[PreallocationSizeMB * 1024 * 1024];
            System.Array.Clear(preallocation, 0, preallocation.Length);
            preallocation = null; // GCに委ねる
            
            // プロセス優先度を少し上げる（CPU効率向上）
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal;
            }
            catch { /* 管理者権限が必要な場合は無視 */ }
            
            System.Diagnostics.Debug.WriteLine($"Intel N100 + 16GB optimization applied:");
            System.Diagnostics.Debug.WriteLine($"  - ThreadPool: Min={MaxConcurrentThreads}, Max={MaxConcurrentThreads * 2}");
            System.Diagnostics.Debug.WriteLine($"  - Memory buffer: {MemoryBufferSizeMB}MB, Preallocation: {PreallocationSizeMB}MB");
            System.Diagnostics.Debug.WriteLine($"  - GC Mode: SustainedLowLatency + LargeObjectHeapCompaction");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Optimization setup error: {ex}");
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var settingsWindow = new SettingsWindow();
        settingsWindow.Owner = this;
        
        if (settingsWindow.ShowDialog() == true)
        {
            // 設定が変更された場合、再読み込み
            LoadSettings();
            System.Diagnostics.Debug.WriteLine("Settings updated from settings window");
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        try
        {
            // 録画停止
            foreach (var kv in _recordingCts.Values)
            {
                try { kv.Cancel(); } catch { }
            }
            _recordingCts.Clear();
            try { _globalRecordingCts?.Cancel(); } catch { }
            
            // タイマー停止
            try { _modeTimer?.Stop(); } catch { }
            try { _dateChangeTimer?.Stop(); } catch { }
        }
        catch { }
    }
    private async Task InitializeAndAutoConnectAsync()
    {
        try
        {
            Core.Initialize();
            _libVLC = new LibVLC();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"LibVLC init error: {ex}");
            WpfMessageBox.Show($"LibVLC 初期化エラー: {ex.Message}");
        }

        // 起動時に ffmpeg が利用可能かチェックし、無ければユーザーに通知
        try
        {
            if (!IsFfmpegAvailable())
            {
                Dispatcher.Invoke(() =>
                {
                    WpfMessageBox.Show("ffmpeg が PATH 上に見つかりません。録画には ffmpeg が必要です。\n\nffmpeg を入手するには https://ffmpeg.org/download.html を参照し、Windows 用のバイナリをダウンロードして PATH に追加するか、実行ファイルをこのアプリケーションと同じフォルダに置いてください。", "ffmpeg 未検出", MessageBoxButton.OK, MessageBoxImage.Warning);
                });
            }
        }
        catch { }

        // ソースコード側でカメラ5台を定義（サンプル。実際の IP/ユーザー/パスワードに置き換えてください）
        var predefined = new[]
        {
            new Camera { Ip = "192.168.2.101", User = "yoshimi", Password = "443865", Status = "未接続", Nickname = "サンルーム" },
            new Camera { Ip = "192.168.2.102", User = "yoshimi", Password = "443865", Status = "未接続", Nickname = "乾燥場" },
            new Camera { Ip = "192.168.2.103", User = "yoshimi", Password = "443865", Status = "未接続", Nickname = "勝手口" },
            new Camera { Ip = "192.168.2.104", User = "yoshimi", Password = "443865", Status = "未接続", Nickname = "車" },
            new Camera { Ip = "192.168.2.105", User = "yoshimi", Password = "443865", Status = "未接続", Nickname = "みそべや" }
        };

        // カメラ初期化を並列処理で高速化（Intel N100向け最適化）
        var initTasks = predefined.Select(cam =>
        {
            Cameras.Add(cam);
            return Task.Run(async () =>
            {
                try
                {
                    await GetRtspUrl(cam);
                    if (!string.IsNullOrEmpty(cam.DisplayRtspUrl))
                    {
                        var ok = await CheckRtspTcpAsync(cam.DisplayRtspUrl, 2000);
                        if (!ok)
                        {
                            cam.Status = "接続不可 (ポート)";
                            System.Diagnostics.Debug.WriteLine($"RTSP host not reachable: {cam.DisplayRtspUrl}");
                            return;
                        }

                        cam.Status = "接続";
                        await Dispatcher.InvokeAsync(() =>
                        {
                            AddVideoElement(cam);
                            ArrangeViews();
                        });
                        
                        // 録画ループを起動（重複しないように管理）
                        lock (_recordingCts)
                        {
                            if (!_recordingCts.ContainsKey(cam))
                            {
                                var cts = new CancellationTokenSource();
                                _recordingCts[cam] = cts;
                                _ = Task.Run(() => RecordingLoopAsync(cam, cts.Token));
                            }
                        }
                    }
                    else
                    {
                        cam.Status = "失敗";
                    }
                }
                catch (Exception ex)
                {
                    cam.Status = $"エラー: {ex.Message}";
                    System.Diagnostics.Debug.WriteLine($"Camera init error {cam.Ip}: {ex}");
                }
            });
        });

        // 全カメラの初期化を並列実行して待機
        await Task.WhenAll(initTasks);
    // 全カメラ同時録画のコーディネータを開始（起動後すぐに開始して、接続済みだけ録画）
    _ = Task.Run(() => StartGlobalRecordingCoordinator());
        // タイマー開始（10秒ごとに表示切替）
        Dispatcher.Invoke(() =>
        {
            _modeTimer = new System.Windows.Threading.DispatcherTimer();
            _modeTimer.Interval = TimeSpan.FromSeconds(10);
            _modeTimer.Tick += (s, e) =>
            {
                try
                {
                    _modeIndex = (_modeIndex + 1) % 6; // 0..5
                    ArrangeViews();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Mode timer tick error: {ex}");
                    // 例外が発生してもタイマーを止めず、次回も走るようにする
                    try { if (_modeTimer != null && !_modeTimer.IsEnabled) _modeTimer.Start(); } catch { }
                }
            };
            _modeTimer.Start();
            
            // 日付変更監視タイマーを設定
            SetupDateChangeTimer();
        });
    }

    // 日付変更監視タイマーのセットアップ
    private void SetupDateChangeTimer()
    {
        _currentDate = DateTime.Now.Date;
        _dateChangeTimer = new System.Windows.Threading.DispatcherTimer();
        _dateChangeTimer.Interval = TimeSpan.FromMinutes(1); // 1分ごとにチェック
        _dateChangeTimer.Tick += (s, e) =>
        {
            try
            {
                var today = DateTime.Now.Date;
                if (today != _currentDate)
                {
                    System.Diagnostics.Debug.WriteLine($"Date change detected: {_currentDate:yyyy-MM-dd} -> {today:yyyy-MM-dd}");
                    OnDateChanged();
                    _currentDate = today;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Date change timer error: {ex}");
            }
        };
        _dateChangeTimer.Start();
        System.Diagnostics.Debug.WriteLine($"Date change timer started. Current date: {_currentDate:yyyy-MM-dd}");
    }

    // 日付変更時の処理
    private void OnDateChanged()
    {
        System.Diagnostics.Debug.WriteLine("Processing date change - restarting all recordings");
        
        // 全録画を停止
        StopAllRecordings();
        
        // 少し待ってから録画を再開
        Task.Delay(2000).ContinueWith(_ =>
        {
            StartAllRecordings();
        });
    }

    // 全録画停止
    private void StopAllRecordings()
    {
        lock (_recordingCts)
        {
            foreach (var kvp in _recordingCts.ToList())
            {
                try
                {
                    kvp.Value.Cancel();
                    kvp.Value.Dispose();
                    System.Diagnostics.Debug.WriteLine($"Stopped recording for camera: {kvp.Key.Nickname ?? kvp.Key.Ip}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error stopping recording for {kvp.Key.Ip}: {ex}");
                }
            }
            _recordingCts.Clear();
        }
    }

    // 全録画開始
    private void StartAllRecordings()
    {
        var connectedCameras = Cameras.Where(cam => cam.Status == "接続" && !string.IsNullOrEmpty(cam.RecordRtspUrl)).ToList();
        
        lock (_recordingCts)
        {
            foreach (var cam in connectedCameras)
            {
                if (!_recordingCts.ContainsKey(cam))
                {
                    var cts = new CancellationTokenSource();
                    _recordingCts[cam] = cts;
                    _ = Task.Run(() => RecordingLoopAsync(cam, cts.Token));
                    System.Diagnostics.Debug.WriteLine($"Started recording for camera: {cam.Nickname ?? cam.Ip}");
                }
            }
        }
    }

    // 全カメラ同時に分境界で録画を開始するコーディネータ
    private async Task StartGlobalRecordingCoordinator()
    {
        // グローバル CTS
        _globalRecordingCts = new CancellationTokenSource();
        var token = _globalRecordingCts.Token;

        // まず次の分の境界まで待つ（例: 12:34:XX -> 次の 12:35:00 まで待機）
        try
        {
            while (!token.IsCancellationRequested)
            {
                var now = DateTime.Now;
                var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(1);
                var wait = next - now;
                if (wait.TotalMilliseconds > 0)
                {
                    try { await Task.Delay(wait, token); } catch { }
                }

                if (token.IsCancellationRequested) break;

                // 分境界で全カメラの録画セグメントを同時に1分分開始（並列処理最適化）
                System.Diagnostics.Debug.WriteLine($"Starting synchronized segment at {DateTime.Now}");
                var cams = new System.Collections.Generic.List<Camera>(Cameras);
                
                // 接続済みカメラを並列でフィルタリング
                var readyCameras = cams.Where(cam => 
                    !string.IsNullOrEmpty(cam.RecordRtspUrl) && cam.Status == "接続"
                ).ToList();
                
                if (readyCameras.Count > 0)
                {
                    // 全カメラの録画を並列開始（Intel N100のマルチコア活用）
                    var recordingTasks = readyCameras.Select(cam =>
                    {
                        return Task.Run(() =>
                        {
                            lock (_recordingCts)
                            {
                                try 
                                { 
                                    if (_recordingCts.ContainsKey(cam)) 
                                    { 
                                        _recordingCts[cam].Cancel(); 
                                        _recordingCts.Remove(cam); 
                                    } 
                                } 
                                catch { }
                                var cts = new CancellationTokenSource();
                                _recordingCts[cam] = cts;
                                // Start single segment recording task (1 minute)
                                return RecordingSegmentOnceAsync(cam, cts.Token);
                            }
                        });
                    });
                    
                    // 全カメラの録画開始を並列実行（ブロックしない）
                    _ = Task.WhenAll(recordingTasks);
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine("No ready cameras for synchronized recording");
                }
                // セグメント間は次の分まで待機
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Global recording coordinator error: {ex}");
        }
    }

    // 単一セグメント（1分）だけ録画するヘルパー
    private async Task RecordingSegmentOnceAsync(Camera camera, CancellationToken token)
    {
        try
        {
            // 出力ファイルは分開始時刻ベース（ニックネーム別フォルダに保存）
            var folderName = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
            // ファイルシステムで使用できない文字を除去
            var safeFolderName = string.Join("_", folderName.Split(System.IO.Path.GetInvalidFileNameChars()));
            var recordingPath = System.IO.Path.Combine(_recordingsBaseDirectory, safeFolderName);
            System.Diagnostics.Debug.WriteLine($"[RecordingSegment] Base directory: {_recordingsBaseDirectory}");
            System.Diagnostics.Debug.WriteLine($"[RecordingSegment] Recording path: {recordingPath}");
            try
            {
                System.IO.Directory.CreateDirectory(recordingPath);
                System.Diagnostics.Debug.WriteLine($"[RecordingSegment] Directory created successfully: {recordingPath}");
            }
            catch (Exception dirEx)
            {
                System.Diagnostics.Debug.WriteLine($"[RecordingSegment] Failed to create directory {recordingPath}: {dirEx.Message}");
                throw;
            }
            var start = DateTime.Now;
            var safeNickname = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
            var safeName = string.Join("_", safeNickname.Split(System.IO.Path.GetInvalidFileNameChars()));
            var filename = $"{safeName}_{start:yyyyMMdd_HHmmss}.mp4";
            var outputFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(recordingPath, filename));
            System.Diagnostics.Debug.WriteLine($"[RecordingSegment] Output file: {outputFile}");

            bool succeeded = false;
            // 1) Try stream copy first (可能なら変換なしで保存して再生確認)
            try
            {
                var convCopy = FFmpeg.Conversions.New();
                convCopy.AddParameter("-rtsp_transport tcp");
                convCopy.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
                convCopy.AddParameter("-c copy -f mp4 -movflags frag_keyframe+empty_moov");
                convCopy.SetOutput(outputFile);
                System.Diagnostics.Debug.WriteLine($"[Segment] Start COPY {camera.Ip} -> {outputFile}");
                await convCopy.Start(token);
                succeeded = true;
            }
            catch (Exception copyEx)
            {
                System.Diagnostics.Debug.WriteLine($"[Segment] COPY failed {camera.Ip}: {copyEx}");
            }

            // 2) HW (QSV) - Intel N100 optimized
            if (!succeeded)
            {
                try
                {
                    var convHw = FFmpeg.Conversions.New();
                    convHw.AddParameter("-hwaccel qsv");
                    convHw.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
                    string timestampFilter = "-vf \"drawtext=text='%{localtime:%Y-%m-%d %H:%M:%S}':x=w-tw-10:y=h-th-10:fontsize=36:fontcolor=white:shadowcolor=black:shadowx=2:shadowy=2:box=1:boxcolor=0x000000AA\"";
                    convHw.AddParameter(timestampFilter);
                    System.Diagnostics.Debug.WriteLine($"HW: Applying timestamp filter: {timestampFilter}");
                    // Intel N100 optimized settings with fMP4 format (unlimited duration)
                    convHw.AddParameter("-c:v hevc_qsv -preset fast -global_quality 23 -look_ahead 0 -c:a aac -b:a 128k -f mp4 -movflags frag_keyframe+empty_moov");
                    convHw.SetOutput(outputFile);
                    System.Diagnostics.Debug.WriteLine($"[Segment] Start HW (N100 optimized) {camera.Ip} -> {outputFile}");
                    await convHw.Start(token);
                    succeeded = true;
                }
                catch (Exception hwEx)
                {
                    System.Diagnostics.Debug.WriteLine($"[Segment] HW failed {camera.Ip}: {hwEx}");
                }
            }

            // 3) SW fallback (libx265) - lightweight preset for Intel N100
            if (!succeeded)
            {
                var convSw = FFmpeg.Conversions.New();
                convSw.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
                string timestampFilter = "-vf \"drawtext=text='%{localtime:%Y-%m-%d %H:%M:%S}':x=w-tw-10:y=h-th-10:fontsize=36:fontcolor=white:shadowcolor=black:shadowx=2:shadowy=2:box=1:boxcolor=0x000000AA\"";
                convSw.AddParameter(timestampFilter);
                System.Diagnostics.Debug.WriteLine($"SW: Applying timestamp filter: {timestampFilter}");
                // Intel N100 optimized software encoding with fMP4 format (unlimited duration)
                convSw.AddParameter("-c:v libx265 -preset ultrafast -crf 28 -c:a aac -b:a 128k -f mp4 -movflags frag_keyframe+empty_moov");
                convSw.SetOutput(outputFile);
                System.Diagnostics.Debug.WriteLine($"[Segment] Start SW (N100 optimized) {camera.Ip} -> {outputFile}");
                await convSw.Start(token);
            }

            // 録画完了後にファイル存在確認
            if (System.IO.File.Exists(outputFile))
            {
                var fileInfo = new System.IO.FileInfo(outputFile);
                System.Diagnostics.Debug.WriteLine($"[RecordingSegment] File created successfully: {outputFile} (Size: {fileInfo.Length} bytes)");
            }
            else
            {
                System.Diagnostics.Debug.WriteLine($"[RecordingSegment] WARNING: File not found after recording: {outputFile}");
            }

            // 録画完了後、フォルダ内のファイル数を管理
            var mgmtFolderName = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
            var mgmtSafeFolderName = string.Join("_", mgmtFolderName.Split(System.IO.Path.GetInvalidFileNameChars()));
            var mgmtRecordingPath = System.IO.Path.Combine(_recordingsBaseDirectory, mgmtSafeFolderName);
            ManageRecordingFiles(mgmtRecordingPath, _maxFilesPerFolder);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RecordingSegmentOnceAsync error for {camera.Ip}: {ex}");
        }
    }
    private void UpdateVideoGrid(int columns, int rows)
    {
    // 今は ArrangeViews がレイアウト制御を行うため、ここでは ArrangeViews を呼ぶ
    ArrangeViews();
    }
    private async Task<bool> CheckRtspTcpAsync(string rtspUrl, int timeoutMs)
    {
        try
        {
            var uri = new Uri(rtspUrl);
            var host = uri.Host;
            var port = uri.IsDefaultPort ? 554 : uri.Port;
            using var cts = new CancellationTokenSource(timeoutMs);
            using var client = new TcpClient();
            var connectTask = client.ConnectAsync(host, port);
            var completed = await Task.WhenAny(connectTask, Task.Delay(timeoutMs, cts.Token));
            if (completed != connectTask) return false;
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
    private bool IsValidIp(string ip)
    {
        return !string.IsNullOrEmpty(ip);
    }

    private bool IsFfmpegAvailable()
    {
        try
        {
            // 1) Try executing `ffmpeg -version` directly (handles 'ffmpeg' without .exe)
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("ffmpeg", "-version")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null)
                {
                    var outp = p.StandardOutput.ReadLine();
                    // allow a small timeout
                    p.WaitForExit(1000);
                    if (!string.IsNullOrWhiteSpace(outp)) return true;
                }
            }
            catch { }

            // 2) check local folder for ffmpeg.exe
            var local = System.IO.Path.Combine(System.AppContext.BaseDirectory, "ffmpeg.exe");
            if (System.IO.File.Exists(local)) return true;

            // 3) fallback: check PATH entries for ffmpeg(.exe)
            try
            {
                var path = System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                var parts = path.Split(System.IO.Path.PathSeparator);
                foreach (var p in parts)
                {
                    try
                    {
                        var candidate = System.IO.Path.Combine(p.Trim(), "ffmpeg.exe");
                        if (System.IO.File.Exists(candidate)) return true;
                        candidate = System.IO.Path.Combine(p.Trim(), "ffmpeg");
                        if (System.IO.File.Exists(candidate)) return true;
                    }
                    catch { }
                }
            }
            catch { }

            return false;
        }
        catch { return false; }
    }
    // UI 経由のカメラ追加/接続処理は廃止しました（ソースコードで5台を定義します）。
    private async Task GetRtspUrl(Camera camera)
    {
        // プロトタイプのため簡易実装。標準ONVIF RTSP URLを構築
        var durl = $"rtsp://{camera.User}:{camera.Password}@{camera.Ip}:554/stream2";
        var rurl = $"rtsp://{camera.User}:{camera.Password}@{camera.Ip}:554/stream1";
        // 同一の URL を表示用 / 録画用にデフォルトで割り当てる。必要ならここで分岐して別の録画用 URL を設定できる。
        camera.DisplayRtspUrl = durl;
        camera.RecordRtspUrl = rurl;
        await Task.CompletedTask;
    }
    private void AddVideoElement(Camera camera)
    {
        try
        {
            if (_libVLC == null)
            {
                camera.Status = "LibVLC未初期化";
                System.Diagnostics.Debug.WriteLine("LibVLC is null, skip adding video view");
                return;
            }

            var videoView = new LibVLCSharp.WPF.VideoView();
            var player = new LibVLCSharp.Shared.MediaPlayer(_libVLC);
            videoView.MediaPlayer = player;

            if (!string.IsNullOrEmpty(camera.DisplayRtspUrl))
            {
                var media = new LibVLCSharp.Shared.Media(_libVLC, camera.DisplayRtspUrl, FromType.FromLocation);
                // 保持して GC を防ぐ
                _mediaPlayers.Add(player);
                _medias.Add(media);

                // サイズ調整: 横/縦を伸縮させる
                videoView.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
                videoView.VerticalAlignment = VerticalAlignment.Stretch;
                videoView.Width = Double.NaN;
                videoView.Height = Double.NaN;

                // 再生イベントで失敗を検出して状態を更新
                player.Playing += (s, e) =>
                {
                    Dispatcher.Invoke(() => camera.Status = "再生中");
                };
                player.EncounteredError += (s, e) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        camera.Status = "再生エラー";
                        WpfMessageBox.Show($"再生エラー: {camera.Ip} のストリームに接続できませんでした。URLと認証情報を確認してください。\n{camera.DisplayRtspUrl}");
                    });
                };

                // Play は非同期的に動くが、即時失敗は false を返す
                var started = player.Play(media);
                if (!started)
                {
                    camera.Status = "再生開始失敗";
                    System.Diagnostics.Debug.WriteLine($"player.Play returned false for {camera.DisplayRtspUrl}");
                }
            }
            else
            {
                camera.Status = "URLなし";
            }

            // VideoView はまずマップに登録。表示は ArrangeViews が担当
            _videoViews[camera] = videoView;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Video view error: {ex}");
            camera.Status = "表示失敗";
        }
    }

    private void ArrangeViews()
    {
        // モード 0: グリッド（上3/下2中央）
        if (_modeIndex == 0)
        {
            // Grid を構築
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var top = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
            var bottom = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };

    for (int i = 0; i < 3 && i < Cameras.Count; i++)
            {
                var cam = Cameras[i];
                if (_videoViews.TryGetValue(cam, out var view))
                {
            DetachFromParent(view);
            var wrapper = new AspectRatioContainer { AspectRatio = 16.0 / 9.0 };
            wrapper.Child = view;
            top.Children.Add(wrapper);
                }
            }
        for (int i = 3; i < 5 && i < Cameras.Count; i++)
            {
                var cam = Cameras[i];
                if (_videoViews.TryGetValue(cam, out var view))
                {
            DetachFromParent(view);
            var wrapper = new AspectRatioContainer { AspectRatio = 16.0 / 9.0 };
            wrapper.Child = view;
            bottom.Children.Add(wrapper);
                }
            }

            Grid.SetRow(top, 0);
            Grid.SetRow(bottom, 1);
            grid.Children.Add(top);
            grid.Children.Add(bottom);

            SingleViewContainer.Content = grid;
            // グリッド時はニックネームを非表示
            try { NicknameOverlay.Visibility = Visibility.Collapsed; NicknameOverlay.Text = string.Empty; } catch { }
        }
        else
        {
            int camIndex = _modeIndex - 1;
            if (camIndex < 0 || camIndex >= Cameras.Count) return;
            var cam = Cameras[camIndex];
            if (!_videoViews.TryGetValue(cam, out var view)) return;

            DetachFromParent(view);
            // 単画面表示: AspectRatioContainer でラップ
            var wrapper = new AspectRatioContainer { AspectRatio = 16.0 / 9.0 };
            wrapper.Child = view;
            // 古いコンテンツを明示的にクリアしておく
            SingleViewContainer.Content = null;
            SingleViewContainer.Content = wrapper;
            // 単画面時はオーバーレイを表示（最前面は XAML の ZIndex で担保）
            try { NicknameOverlay.Text = cam.Nickname ?? string.Empty; NicknameOverlay.Visibility = Visibility.Visible; } catch { }
        }
    }

    // VisualTree / LogicalTree 上の親から要素を安全に切り離すユーティリティ
    private void DetachFromParent(FrameworkElement element)
    {
        if (element == null) return;
        try
        {
            var parent = element.Parent;
            if (parent is WpfPanel WpfPanel)
            {
                if (WpfPanel.Children.Contains(element)) WpfPanel.Children.Remove(element);
                return;
            }
            if (parent is Decorator decorator)
            {
                if (decorator.Child == element) decorator.Child = null;
                return;
            }
            if (parent is ContentControl contentControl)
            {
                if (contentControl.Content == element) contentControl.Content = null;
                return;
            }
            // 最終手段: VisualTree の親を探して WpfPanel なら削除を試みる
            var visualParent = System.Windows.Media.VisualTreeHelper.GetParent(element);
            if (visualParent is WpfPanel vpanel)
            {
                if (vpanel.Children.Contains(element)) vpanel.Children.Remove(element);
                return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"DetachFromParent error: {ex}");
        }
    }
    private async void SaveAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
                foreach (var camera in Cameras)
                {
                    // RTSP URL が設定されていれば録画を行う
                    if (!string.IsNullOrEmpty(camera.RecordRtspUrl))
                    {
                        await SaveVideo(camera);
                    }
            }
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"保存エラー: {ex.Message}");
        }
    }
    private async Task SaveVideo(Camera camera)
    {
        try
        {
            // ニックネーム別フォルダに保存
            var folderName = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
            var safeFolderName = string.Join("_", folderName.Split(System.IO.Path.GetInvalidFileNameChars()));
            var recordingPath = System.IO.Path.Combine(_recordingsBaseDirectory, safeFolderName);
            System.Diagnostics.Debug.WriteLine($"[SaveVideo] Base directory: {_recordingsBaseDirectory}");
            System.Diagnostics.Debug.WriteLine($"[SaveVideo] Recording path: {recordingPath}");
            try
            {
                System.IO.Directory.CreateDirectory(recordingPath);
                System.Diagnostics.Debug.WriteLine($"[SaveVideo] Directory created successfully: {recordingPath}");
            }
            catch (Exception dirEx)
            {
                System.Diagnostics.Debug.WriteLine($"[SaveVideo] Failed to create directory {recordingPath}: {dirEx.Message}");
                throw;
            }
            var safeNickname = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
            var safeName = string.Join("_", safeNickname.Split(System.IO.Path.GetInvalidFileNameChars()));
            var outputFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(recordingPath, $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.avi"));
            System.Diagnostics.Debug.WriteLine($"[SaveVideo] Output file: {outputFile}");
            // Xabe.FFmpeg の Conversions API を安全に使用する
            var conversion = FFmpeg.Conversions.New();
            // 入力 URL をクオート
                conversion.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
            conversion.AddParameter("-hwaccel qsv -c:v hevc_qsv -f mp4 -movflags frag_keyframe+empty_moov");
            conversion.SetOutput(outputFile);
            await conversion.Start();
            WpfMessageBox.Show($"保存完了: {outputFile}");

            // 保存完了後、フォルダ内のファイル数を管理
            ManageRecordingFiles(recordingPath, _maxFilesPerFolder);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show($"保存失敗: {ex.Message}");
        }
    }

    // 録画ループ: 日付変更対応、1時間ごとに分割する
    private async Task RecordingLoopAsync(Camera camera, CancellationToken token)
    {
        // 簡易なバックオフやエラー処理を行いつつ無限ループで記録
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrEmpty(camera.RecordRtspUrl))
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { });
                    continue;
                }

                // ニックネーム別フォルダに保存
                var folderName = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
                var safeFolderName = string.Join("_", folderName.Split(System.IO.Path.GetInvalidFileNameChars()));
                var recordingPath = System.IO.Path.Combine(_recordingsBaseDirectory, safeFolderName);
                System.Diagnostics.Debug.WriteLine($"[RecordingLoop] Recording path: {recordingPath}");
                try
                {
                    System.IO.Directory.CreateDirectory(recordingPath);
                }
                catch (Exception dirEx)
                {
                    System.Diagnostics.Debug.WriteLine($"[RecordingLoop] Failed to create directory {recordingPath}: {dirEx.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { });
                    continue;
                }
                
                var safeNickname = string.IsNullOrEmpty(camera.Nickname) ? camera.Ip ?? "unknown" : camera.Nickname;
                var safeName = string.Join("_", safeNickname.Split(System.IO.Path.GetInvalidFileNameChars()));
                
                // 現在時刻を記録開始時刻として保存
                var recordingStartTime = DateTime.Now;
                var filename = $"{safeName}_{recordingStartTime:yyyyMMdd_HHmmss}.mp4";
                var outputFile = System.IO.Path.GetFullPath(System.IO.Path.Combine(recordingPath, filename));
                System.Diagnostics.Debug.WriteLine($"[RecordingLoop] Output file: {outputFile}");

                // まずハードウェア支援（QSV）で試す。失敗したらソフトウェア(libx265)にフォールバックする。
                bool succeeded = false;
                // Try hardware QSV with optimized settings for Intel N100
                try
                {
                    var convHw = FFmpeg.Conversions.New();
                    convHw.AddParameter("-hwaccel qsv");
                    convHw.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
                    
                    // Intel N100 + 16GB RAM最適化: 大容量メモリバッファでCPU/GPU負担軽減
                    convHw.AddParameter($"-bufsize {MemoryBufferSizeMB}M");          // 512MB出力バッファ
                    convHw.AddParameter("-probesize 100M");                         // 100MB解析バッファ
                    convHw.AddParameter("-analyzeduration 10000000");               // 10秒解析時間
                    convHw.AddParameter("-thread_queue_size 1024");                 // 大きなキューサイズ
                    
                    // Intel N100 QSV最適化設定
                    convHw.AddParameter("-c:v hevc_qsv -preset fast -global_quality 23 -look_ahead 0 -c:a aac -b:a 128k -f mp4 -movflags frag_keyframe+empty_moov");
                    convHw.SetOutput(outputFile);
                    System.Diagnostics.Debug.WriteLine($"Start HW recording (N100+16GB optimized) for {camera.Ip} -> {outputFile}");
                    await convHw.Start(token);
                    succeeded = true;
                }
                catch (OperationCanceledException)
                {
                    System.Diagnostics.Debug.WriteLine($"HW recording cancelled for {camera.Ip}");
                    succeeded = true; // 正常な停止として扱う
                }
                catch (Exception hwEx)
                {
                    System.Diagnostics.Debug.WriteLine($"HW recording failed for {camera.Ip}: {hwEx}");
                }

                if (!succeeded)
                {
                    // ソフトウェアエンコードで再試行
                    try
                    {
                        var convSw = FFmpeg.Conversions.New();
                        convSw.AddParameter($"-i \"{camera.RecordRtspUrl}\"");
                        
                        // Intel N100 + 16GB RAM最適化: ソフトウェアエンコード用大容量バッファ
                        convSw.AddParameter($"-bufsize {MemoryBufferSizeMB}M");      // 512MB出力バッファ
                        convSw.AddParameter("-probesize 100M");                     // 100MB解析バッファ
                        convSw.AddParameter("-analyzeduration 10000000");           // 10秒解析時間
                        convSw.AddParameter("-thread_queue_size 1024");             // 大きなキューサイズ
                        convSw.AddParameter("-threads 4");                          // 4コア最大活用
                        
                        // Intel N100 ソフトウェアエンコード最適化
                        convSw.AddParameter("-c:v libx265 -preset ultrafast -crf 28 -c:a aac -b:a 128k -f mp4 -movflags frag_keyframe+empty_moov");
                        convSw.SetOutput(outputFile);
                        System.Diagnostics.Debug.WriteLine($"Start SW recording (N100+16GB optimized) for {camera.Ip} -> {outputFile}");
                        await convSw.Start(token);
                        succeeded = true;
                    }
                    catch (OperationCanceledException)
                    {
                        System.Diagnostics.Debug.WriteLine($"SW recording cancelled for {camera.Ip}");
                        succeeded = true; // 正常な停止として扱う
                    }
                    catch (Exception swEx)
                    {
                        System.Diagnostics.Debug.WriteLine($"SW recording failed for {camera.Ip}: {swEx}");
                        // エラー時は短い待ちで再試行ループへ
                        try { await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { }); } catch { }
                    }
                }

                // 録画完了後、フォルダ内のファイル数を管理
                if (succeeded)
                {
                    ManageRecordingFiles(recordingPath, _maxFilesPerFolder);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Recording error for {camera.Ip}: {ex}");
                // 失敗したら少し待って再試行
                try { await Task.Delay(TimeSpan.FromSeconds(5), token).ContinueWith(_ => { }); } catch { }
            }
        }
    }

    // 録画ディレクトリの妥当性を検証し、必要に応じて作成する
    private void ValidateRecordingDirectory()
    {
        try
        {
            System.Diagnostics.Debug.WriteLine($"[Directory Validation] Configured recording directory: {_recordingsBaseDirectory}");
            
            // 絶対パスに変換
            var fullPath = System.IO.Path.GetFullPath(_recordingsBaseDirectory);
            System.Diagnostics.Debug.WriteLine($"[Directory Validation] Full path: {fullPath}");
            
            // ディレクトリの作成を試行
            System.IO.Directory.CreateDirectory(fullPath);
            System.Diagnostics.Debug.WriteLine($"[Directory Validation] Recording directory is ready: {fullPath}");
            
            // 書き込み権限のテスト
            var testFile = System.IO.Path.Combine(fullPath, "test_write_permission.tmp");
            try
            {
                System.IO.File.WriteAllText(testFile, "test");
                System.IO.File.Delete(testFile);
                System.Diagnostics.Debug.WriteLine($"[Directory Validation] Write permission confirmed");
            }
            catch (Exception writeEx)
            {
                System.Diagnostics.Debug.WriteLine($"[Directory Validation] Write permission test failed: {writeEx.Message}");
                WpfMessageBox.Show($"録画ディレクトリへの書き込み権限がありません: {fullPath}\n\n別のディレクトリを設定するか、管理者権限で実行してください。", 
                    "権限エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Directory Validation] Failed to validate recording directory: {ex.Message}");
            WpfMessageBox.Show($"録画ディレクトリの設定に問題があります: {_recordingsBaseDirectory}\n\nエラー: {ex.Message}\n\n設定を確認してください。", 
                "ディレクトリエラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // フォルダ内のファイル数を制限し、古いファイルを削除するヘルパー
    private void ManageRecordingFiles(string folderPath, int maxFiles = 3)
    {
        try
        {
            if (!System.IO.Directory.Exists(folderPath)) return;

            var files = System.IO.Directory.GetFiles(folderPath, "*.mp4")
                .Select(f => new System.IO.FileInfo(f))
                .OrderByDescending(f => f.CreationTime)
                .ToArray();

            // maxFiles を超える古いファイルを削除
            if (files.Length > maxFiles)
            {
                var filesToDelete = files.Skip(maxFiles);
                foreach (var file in filesToDelete)
                {
                    try
                    {
                        file.Delete();
                        System.Diagnostics.Debug.WriteLine($"Deleted old recording: {file.Name}");
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to delete {file.Name}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ManageRecordingFiles error: {ex}");
        }
    }
}
