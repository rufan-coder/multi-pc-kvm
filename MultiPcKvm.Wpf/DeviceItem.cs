using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MultiPcKvm.Wpf
{
    // ─────────────────────────────────────────────────────────────
    //  기기 목록에 한 줄로 표시될 정보.
    //
    //  INotifyPropertyChanged 를 구현하는 이유:
    //    값이 바뀌었을 때 화면이 저절로 다시 그려지게 하려는 것이다.
    //    이게 없으면 값을 바꿔도 화면은 예전 값을 그대로 보여준다.
    //
    //    예: 연결이 되면 StatusText 를 "연결됨" 으로 바꾸는데,
    //        알림을 보내야 화면의 글자도 같이 바뀐다.
    // ─────────────────────────────────────────────────────────────
    public class DeviceItem : INotifyPropertyChanged
    {
        public Guid DeviceId { get; set; }

        public string IpAddress { get; set; } = "";

        public int TcpPort { get; set; }

        // 마지막으로 응답이 온 시각.
        // 일정 시간 지나면 목록에서 지운다 (PC 가 꺼졌을 수 있으므로)
        public DateTime LastSeen { get; set; } = DateTime.Now;


        private string _name = "";
        public string Name
        {
            get => _name;
            set => Set(ref _name, value);
        }

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => Set(ref _statusText, value);
        }

        private bool _isConnected;
        public bool IsConnected
        {
            get => _isConnected;
            set
            {
                if (Set(ref _isConnected, value))
                {
                    // 연결 여부가 바뀌면 버튼 글자도 같이 바뀌어야 한다.
                    OnPropertyChanged(nameof(ActionText));
                }
            }
        }

        // 버튼을 잠갔는가.
        //
        // 누군가 내 PC 를 조종하는 동안에는 목록의 모든 버튼을 잠근다.
        // 한 방향만 허용하기 때문이다.
        //   · 조종 중인 상대에게 반대로 연결 → 서로 조종 (뺐음)
        //   · 다른 기기에 연결 → 지금 줄을 정리하면서 조종 중인 상대가 끊김
        private bool _isLocked;
        public bool IsLocked
        {
            get => _isLocked;
            set
            {
                if (Set(ref _isLocked, value))
                    OnPropertyChanged(nameof(CanAct));
            }
        }

        // 버튼을 누를 수 있는가
        public bool CanAct => !IsLocked;

        // 버튼에 표시될 글자
        public string ActionText => IsConnected ? "연결 끊기" : "연결";


        // ── 알림 장치 ─────────────────────────────────────────

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        // 값이 실제로 바뀐 경우에만 알린다.
        // 같은 값을 계속 넣을 때마다 화면을 다시 그리면 낭비다.
        private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(name);
            return true;
        }
    }
}
