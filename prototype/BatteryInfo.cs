using System.Runtime.InteropServices;

namespace MacDockPrototype;

/// <summary>
/// 电池状态（kernel32 GetSystemPowerStatus）。台式机没有电池：
/// BatteryFlag 带 128（NoBattery）且 BatteryLifePercent = 255（Unknown），据此判定为无电池。
/// </summary>
internal static class BatteryInfo
{
    internal sealed record Info(bool HasBattery, int Percent, bool Charging, bool OnAc, int SecondsRemaining);

    [StructLayout(LayoutKind.Sequential)]
    struct PowerStatus
    {
        public byte ACLineStatus;        // 0 = 离开市电（电池供电），1 = 接通市电，255 = 未知
        public byte BatteryFlag;         // 1=High 2=Low 4=Critical 8=Charging 128=NoBattery
        public byte BatteryLifePercent;  // 0..100；255 = 未知
        public byte Reserved1;
        public uint BatteryLifeTime;     // 秒；0xFFFFFFFF = 未知
        public uint BatteryFullLifeTime; // 秒；0xFFFFFFFF = 未知
    }

    [DllImport("kernel32.dll")]
    static extern bool GetSystemPowerStatus(out PowerStatus status);

    public static Info? TryGet()
    {
        try
        {
            if (!GetSystemPowerStatus(out var s)) return null;
            bool has = (s.BatteryFlag & 128) == 0 && s.BatteryLifePercent != 255;
            int seconds = s.BatteryLifeTime == 0xFFFFFFFF ? -1 : (int)s.BatteryLifeTime;
            return new Info(has, has ? s.BatteryLifePercent : -1,
                has && (s.BatteryFlag & 8) != 0, s.ACLineStatus == 1, seconds);
        }
        catch { return null; }
    }
}
