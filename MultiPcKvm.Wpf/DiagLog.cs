using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;    // Path, File, FileInfo (진단 기록 파일). WPF 프로젝트는 System.IO 를 자동으로 넣어주지 않는다
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using MultiPcKvm.App;
using MultiPcKvm.App.Storage;
using MultiPcKvm.Common;
using MultiPcKvm.Network.Configuration;
using MultiPcKvm.Network.Connection;
using MultiPcKvm.Network.Discovery;
using MultiPcKvm.Windows;

namespace MultiPcKvm.Wpf
{
    // ─────────────────────────────────────────────────────────────
    //  진단 기록 (원인 찾기용)
    //
    //  검색·연결에서 무슨 일이 있었는지 시간순으로 텍스트 파일에 남긴다.
    //
    //  왜 필요한가:
    //    "같은 네트워크인데 오프라인", "가끔만 연결됨" 같은 문제는
    //    화면만 봐서는 어디서 막혔는지 알 수 없다.
    //    VS 출력 창에는 우리 코드의 기록이 안 남는다. (예외 이름만 찍힌다)
    //
    //  위치: 실행 파일 옆 (bin\Debug\net10.0-windows\kvm-log.txt)
    //    bin 폴더는 git 에 안 올라가므로 저장소를 더럽히지 않는다.
    //
    //  크기: 1MB 가 넘으면 켤 때 kvm-log.old.txt 로 옮기고 새로 시작한다.
    //
    //  여러 스레드(화면, 네트워크)에서 동시에 불리므로 lock 으로 한 줄씩 쓴다.
    //  기록 실패는 무시한다. 기록 때문에 프로그램이 멈추면 안 된다.
    // ─────────────────────────────────────────────────────────────
    internal static class DiagLog
    {
        public static readonly string FilePath =
            Path.Combine(AppContext.BaseDirectory, "kvm-log.txt");

        private static readonly object _lock = new object();

        public static void Start()
        {
            try
            {
                lock (_lock)
                {
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1_000_000)
                    {
                        string old = Path.Combine(AppContext.BaseDirectory, "kvm-log.old.txt");
                        File.Copy(FilePath, old, overwrite: true);
                        File.Delete(FilePath);
                    }
                }
            }
            catch
            {
            }

            Write("");
            Write("════════ 프로그램 시작 ════════");
            Write($"PC 이름 {Environment.MachineName}");

            // 이 PC 의 네트워크 주소들. (어느 망에 붙어 있었는지 나중에 확인하려고)
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                        continue;

                    foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            Write($"내 주소 | {nic.Name} | {a.Address}/{a.PrefixLength}");
                    }
                }
            }
            catch (Exception ex)
            {
                Write("내 주소 확인 실패 | " + ex.Message);
            }
        }

        public static void Write(string text)
        {
            try
            {
                lock (_lock)
                {
                    File.AppendAllText(FilePath,
                        $"{DateTime.Now:HH:mm:ss.fff}  {text}{Environment.NewLine}");
                }
            }
            catch
            {
            }
        }
    }
}
