using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace MacDockPrototype;

/// <summary>
/// 读 Windows 通知库（%LOCALAPPDATA%\Microsoft\Windows\Notifications\wpndatabase.db）
/// 里某条 toast 的 <c>launch</c> / <c>activationType</c>。
///
/// 为什么要绕到这里读：
/// <c>UserNotificationListener</c> 返回的 <c>Notification</c> 只有 <c>Visual</c> 和
/// <c>ExpirationTime</c>，<b>没有</b> launch（点击后去哪）和 activationType。
/// 而这两个字段是应用发通知时自己写进 toast XML 的，明文存在库的 Payload 列里；
/// 原生点击就是靠它们把用户送到具体页面。少了它们，点通知只能"打开应用"。
///
/// 库是未文档化的私有格式，所以这里所有失败路径都返回 null，调用方退回"激活应用窗口"，
/// 不能让读库出问题影响点击通知这件基本功能。
/// </summary>
internal static class NotificationStore
{
    /// <summary>一条 toast 的点击目标。字段含义同 toast XML 的根节点属性。</summary>
    internal sealed class Target
    {
        /// <summary>应用自己写的启动参数；protocol 类型时是一个 URI。</summary>
        public string Launch = "";
        /// <summary>protocol / foreground / background；空串表示没写（等同 foreground）。</summary>
        public string ActivationType = "";
        /// <summary>发这条通知的应用 AUMID（库里的 NotificationHandler.PrimaryId）。读不到就空。</summary>
        public string Aumid = "";

        public bool HasLaunch => !string.IsNullOrWhiteSpace(Launch);
    }

    const int SqliteOk = 0;
    const int SqliteRow = 100;
    const int SqliteDone = 101;
    const int OpenReadOnly = 0x00000001;
    const int OpenUri = 0x00000040;

    /// <summary>只读打开，且允许用 URI 形式（要带 mode=ro）。</summary>
    static readonly Regex ToastRoot = new(@"<toast\b([^>]*)>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Attribute = new(@"([A-Za-z_][\w\-]*)\s*=\s*""([^""]*)""", RegexOptions.Compiled);

    static string DbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Windows", "Notifications", "wpndatabase.db");

    /// <summary>
    /// 按通知 Id 取点击目标。拿不到（库里没有这条 / 是 tile 不是 toast / 读失败）返回 null。
    /// 这是点击路径上的调用，内部有 busy_timeout，不会长时间卡住 UI。
    /// </summary>
    public static Target? Read(uint id)
    {
        if (id == 0) return null;
        try
        {
            var row = QueryRow(id);
            if (row == null) return null;
            var target = Parse(row.Value.Payload);
            if (target == null) return null;
            // AUMID 从库里一起带出来：不依赖监听器给的字段，两边都空时才真的没法激活
            if (!string.IsNullOrWhiteSpace(row.Value.Aumid)) target.Aumid = row.Value.Aumid;
            return target;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("notifdb: read failed " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>取某条通知的原始 toast XML（自检/日志用）。</summary>
    public static string? QueryPayload(uint id)
    {
        foreach (var uri in new[] { $"file:{DbPath}?mode=ro", $"file:{DbPath}?immutable=1" })
        {
            var row = QueryWithUri(uri, id);
            if (row?.Payload != null) return row.Value.Payload;
        }
        return null;
    }

    /// <summary>通知的 Payload + 发它的应用 AUMID（NotificationHandler.PrimaryId）。</summary>
    readonly struct Row
    {
        public readonly string Payload;
        public readonly string Aumid;
        public Row(string payload, string aumid) { Payload = payload; Aumid = aumid; }
    }

    static Row? QueryRow(uint id)
    {
        foreach (var uri in new[] { $"file:{DbPath}?mode=ro", $"file:{DbPath}?immutable=1" })
        {
            var row = QueryWithUri(uri, id);
            if (row != null) return row;
        }
        return null;
    }

    static Row? QueryWithUri(string uri, uint id)
    {
        IntPtr db = IntPtr.Zero, stmt = IntPtr.Zero, namePtr = IntPtr.Zero;
        try
        {
            namePtr = Utf8Z(uri);
            var rc = sqlite3_open_v2(namePtr, out db, OpenReadOnly | OpenUri, IntPtr.Zero);
            if (rc != SqliteOk || db == IntPtr.Zero) return null;
            // 库被 WPN 服务占着；给一点等待时间，超时就放弃（不阻塞点击）
            sqlite3_busy_timeout(db, 250);

            var sql = Utf8Z(
                "select n.Payload, coalesce(h.PrimaryId, '') from Notification n " +
                "left join NotificationHandler h on h.RecordId = n.HandlerId " +
                "where n.Id = ?1 limit 1");
            try
            {
                if (sqlite3_prepare_v2(db, sql, -1, out stmt, IntPtr.Zero) != SqliteOk || stmt == IntPtr.Zero) return null;
                sqlite3_bind_int64(stmt, 1, id);
                if (sqlite3_step(stmt) != SqliteRow) return null;

                var payload = ColumnText(stmt, 0);
                if (string.IsNullOrEmpty(payload)) return null;
                return new Row(payload, ColumnText(stmt, 1) ?? "");
            }
            finally
            {
                Marshal.FreeHGlobal(sql);
            }
        }
        catch { return null; }
        finally
        {
            if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
            if (db != IntPtr.Zero) sqlite3_close_v2(db);
            if (namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
        }
    }

    static string? ColumnText(IntPtr stmt, int column)
    {
        var text = sqlite3_column_text(stmt, column);
        var bytes = sqlite3_column_bytes(stmt, column);
        if (text == IntPtr.Zero || bytes <= 0) return null;
        var buf = new byte[bytes];
        Marshal.Copy(text, buf, 0, bytes);
        return Encoding.UTF8.GetString(buf);
    }

    /// <summary>从 toast XML 里取根节点属性。tile / badge 载荷没有 launch，返回 null。</summary>
    internal static Target? Parse(string xml)
    {
        var root = ToastRoot.Match(xml);
        if (!root.Success) return null;

        var target = new Target();
        foreach (Match m in Attribute.Matches(root.Groups[1].Value))
        {
            var key = m.Groups[1].Value;
            var value = Unescape(m.Groups[2].Value);
            if (key.Equals("launch", StringComparison.OrdinalIgnoreCase)) target.Launch = value;
            else if (key.Equals("activationType", StringComparison.OrdinalIgnoreCase)) target.ActivationType = value;
        }
        return target.HasLaunch || target.ActivationType.Length > 0 ? target : null;
    }

    static string Unescape(string s) => s
        .Replace("&quot;", "\"")
        .Replace("&apos;", "'")
        .Replace("&lt;", "<")
        .Replace("&gt;", ">")
        .Replace("&amp;", "&");

    static IntPtr Utf8Z(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    // ---------- winsqlite3.dll（Windows 自带，无需额外依赖） ----------

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(IntPtr filename, out IntPtr db, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, IntPtr sql, int bytes, out IntPtr stmt, IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr stmt, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_bytes(IntPtr stmt, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close_v2(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(IntPtr db, int ms);
}
