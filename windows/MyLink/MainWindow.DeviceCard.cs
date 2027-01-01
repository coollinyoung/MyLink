using System.ComponentModel;

namespace MyLink;

public partial class MainWindow
{
    internal sealed record CardColorChoice(string Name, string Hex);
    internal static readonly CardColorChoice[] CardColorOptions =
    [
        new("皇家藍", "#2563EB"),
        new("晴空藍", "#0EA5E9"),
        new("湖水青", "#06B6D4"),
        new("翡翠綠", "#10B981"),
        new("萊姆綠", "#65A30D"),
        new("暖陽橘", "#F59E0B"),
        new("珊瑚橘", "#F97316"),
        new("莓果紅", "#EF4444"),
        new("櫻花粉", "#EC4899"),
        new("夢幻紫", "#8B5CF6"),
    ];
    private static readonly string[] TileColors = ["#0EA5E9", "#10B981", "#8B5CF6", "#F59E0B", "#EC4899", "#06B6D4", "#3B82F6"];
    internal static string CardColor(string id)
    {
        uint hash = 0;
        foreach (char ch in id) hash = unchecked(hash * 31 + ch);
        return TileColors[hash % TileColors.Length];
    }

    internal static string? ValidCardColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        string trimmed = hex.Trim();
        if (trimmed.Length != 7 || trimmed[0] != '#') return null;
        for (int i = 1; i < 7; i++)
            if (!Uri.IsHexDigit(trimmed[i])) return null;
        return trimmed.ToUpperInvariant();
    }

    internal sealed class DeviceCard(Device device, bool local, bool owner, bool synced, string? pending, string? nickname,
        CardTag? tag = null, string? groupTitle = null, bool hasSavedPassword = false)
        : INotifyPropertyChanged
    {
        public Device Device { get; private set; } = device;
        public bool Local => local;
        public CardTag? Tag => tag;
        public bool Favorite => Tag?.Favorite == true;
        public string? GroupTitle => groupTitle;
        public bool CanManage => local || owner;
        public string Original { get; private set; } = local ? pending ?? device.Name : device.Name;
        public string? Nickname { get; private set; } = nickname;
        public string Title => Nickname ?? Original;
        public string Marker => local ? "本機" : (!Device.Online && HasSavedPassword ? "已記密碼" : "");
        public string Subtitle => Nickname != null ? Original :
            (Device.Owner ? "管理者" : Device.Kind == "laptop" ? "筆記型電腦" : "桌上型電腦");
        private string quality = Quality(device, synced);
        public bool HasSavedPassword { get; private set; } = hasSavedPassword;
        public string Detail => !local && !Device.Online && HasSavedPassword
            ? $"{Original}  ·  {Number}\n{quality}  ·  已記住無人值守密碼  ·  雙擊直接連入"
            : $"{Original}  ·  {Number}\n{quality}" + (CanConnect ? "  ·  雙擊連線" : "");
        public string Color { get; private set; } = Lamp(device, synced);
        public string Number => AssistIdentity.Valid(Device.AssistId)
            ? "ID " + AssistIdentity.Format(Device.AssistId!) : "ID 等待同步";
        public string Label => Number;
        public string Tile => ValidCardColor(Tag?.Color) ?? (local ? "#2563EB" : CardColor(Device.AssistId ?? Device.Id.ToString("N")));
        public bool CanConnect { get; private set; } = !local && ((synced && device.Online) || hasSavedPassword);

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(Device next, bool connected, string? pendingName, string? alias, bool savedPassword = false)
        {
            var original = local ? pendingName ?? next.Name : next.Name;
            var detail = Quality(next, connected);
            var color = Lamp(next, connected);
            if (Device == next && Original == original && quality == detail && Color == color &&
                Nickname == alias && HasSavedPassword == savedPassword) return;
            Device = next;
            HasSavedPassword = savedPassword;
            CanConnect = !local && ((connected && next.Online) || savedPassword);
            Original = original;
            Nickname = alias;
            quality = detail;
            Color = color;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
