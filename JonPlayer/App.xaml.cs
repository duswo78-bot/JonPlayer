using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace JonPlayer
{
    public partial class App : System.Windows.Application
    {
        // 단일 인스턴스: 탐색기에서 여러 파일을 선택해 열면 파일마다 프로세스가 실행되므로,
        // 첫 번째 인스턴스에 파일 경로를 전달하고 나머지는 종료한다.
        private static readonly string InstanceKey = "JonPlayer_" + Environment.UserName;
        private Mutex? _singleInstanceMutex;
        private CancellationTokenSource? _pipeCts;
        private readonly List<string> _pendingFiles = new List<string>();
        private readonly object _pendingLock = new object();
        private DispatcherTimer? _deliverTimer;

        protected override void OnStartup(System.Windows.StartupEventArgs e)
        {
            string[] args = e.Args ?? Array.Empty<string>();

            try
            {
                _singleInstanceMutex = new Mutex(true, "Local\\" + InstanceKey, out bool createdNew);
                if (!createdNew)
                {
                    _singleInstanceMutex.Dispose();
                    _singleInstanceMutex = null;
                    // 이미 실행 중이면 파일 목록만 전달하고 이 프로세스는 종료 (인자 없이 실행하면 새 창 허용)
                    if (args.Length > 0 && TrySendToRunningInstance(args))
                    {
                        Shutdown();
                        return;
                    }
                }
            }
            catch
            {
                // 뮤텍스 실패 시 단일 인스턴스 없이 계속 실행
            }

            try
            {
                base.OnStartup(e);
            }
            catch (Exception ex)
            {
                string msg = ex.ToString();
                while (ex.InnerException != null) { ex = ex.InnerException; msg += "--- INNER ---" + ex.ToString(); }
                try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.txt"), msg); } catch { }
                Environment.Exit(1);
            }

            if (_singleInstanceMutex != null)
            {
                StartPipeServer();
            }

            if (args.Length > 0)
            {
                EnqueueFiles(args);
            }
        }

        protected override void OnExit(System.Windows.ExitEventArgs e)
        {
            try { _pipeCts?.Cancel(); } catch { }
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex?.Dispose(); } catch { }
            base.OnExit(e);
        }

        private static bool TrySendToRunningInstance(string[] args)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", InstanceKey, PipeDirection.Out);
                client.Connect(5000);
                byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args));
                client.Write(data, 0, data.Length);
                client.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void StartPipeServer()
        {
            _pipeCts = new CancellationTokenSource();
            var token = _pipeCts.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var server = new NamedPipeServerStream(
                            InstanceKey, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using (server)
                                using (var reader = new StreamReader(server, Encoding.UTF8))
                                {
                                    string json = await reader.ReadToEndAsync().ConfigureAwait(false);
                                    string[]? files = JsonSerializer.Deserialize<string[]>(json);
                                    if (files != null && files.Length > 0)
                                    {
                                        Dispatcher.BeginInvoke(new Action(() => EnqueueFiles(files)));
                                    }
                                }
                            }
                            catch { /* 잘못된 클라이언트 무시 */ }
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        await Task.Delay(200).ConfigureAwait(false);
                    }
                }
            });
        }

        // 여러 프로세스에서 거의 동시에 들어오는 파일을 모아서 한 번에 재생목록으로 로드한다.
        private void EnqueueFiles(IEnumerable<string> files)
        {
            lock (_pendingLock)
            {
                _pendingFiles.AddRange(files);
            }

            if (_deliverTimer == null)
            {
                _deliverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _deliverTimer.Tick += (s, ev) => DeliverPendingFiles();
            }
            _deliverTimer.Stop();
            _deliverTimer.Start();
        }

        private void DeliverPendingFiles()
        {
            _deliverTimer?.Stop();

            if (MainWindow is not MainWindow window || !window.IsLoaded)
            {
                // 메인 창 준비 전이면 잠시 후 다시 시도
                _deliverTimer?.Start();
                return;
            }

            string[] files;
            lock (_pendingLock)
            {
                files = _pendingFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                _pendingFiles.Clear();
            }

            if (files.Length == 0) return;

            if (files.Length > 1)
            {
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            }

            window.LoadExternalFiles(files);

            if (window.WindowState == System.Windows.WindowState.Minimized)
            {
                window.WindowState = System.Windows.WindowState.Normal;
            }
            window.Activate();
        }
    }
}
