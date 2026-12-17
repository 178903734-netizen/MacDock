using System.IO;
using System;
using System.Runtime.InteropServices;

namespace MacDockPrototype;

// 每项独立提交。PreDeleteItem 否决非回收请求，PostDeleteItem 的新对象指针是 Shell
// 对当前文件的回收凭据。不能用移动前后数量的差值替代。
internal static class ShellRecycle
{
    const uint RecycleOnDelete = 0x00080000, WantNukeWarning = 0x4000, Silent = 4, NoErrorUi = 0x400;
    const uint RecycleIfPossible = 0x80;
    const int Cancelled = unchecked((int)0x800704C7);

    // 与回收共用 Shell 的 COM 声明。保留系统的进度、权限和重名询问。
    internal static Task<bool> Transfer(string[] paths, string folder, bool move, IntPtr owner)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            IFileOperation? op = null;
            var refs = new List<IShellItem>();
            IShellItem Item(string path)
            {
                var iid = typeof(IShellItem).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item);
                refs.Add(item);
                return item;
            }
            try
            {
                op = (IFileOperation)new FileOperation();
                op.SetOperationFlags(0x40); // FOF_ALLOWUNDO
                if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);
                var target = Item(folder);
                foreach (var path in paths)
                {
                    var source = Item(path);
                    if (move) op.MoveItem(source, target, null, IntPtr.Zero);
                    else op.CopyItem(source, target, null, IntPtr.Zero);
                }
                int hr = op.PerformOperations();
                op.GetAnyOperationsAborted(out bool aborted);
                done.TrySetResult(hr >= 0 && !aborted);
            }
            catch (Exception) { done.TrySetResult(false); }
            finally
            {
                foreach (var item in refs) Marshal.ReleaseComObject(item);
                if (op != null) Marshal.ReleaseComObject(op);
            }
        }) { IsBackground = true, Name = "MacDock.DesktopDrop" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }

    internal static bool TryMove(string path, IntPtr owner, out string detail)
    {
        IFileOperation? op = null;
        IShellItem? item = null;
        try
        {
            var iid = typeof(IShellItem).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
            var sink = new Receipt(path);
            op = (IFileOperation)new FileOperation();
            op.SetOperationFlags(RecycleOnDelete | WantNukeWarning | Silent | NoErrorUi);
            if (owner != IntPtr.Zero) op.SetOwnerWindow(owner);
            op.DeleteItem(item, sink);
            int hr = op.PerformOperations();
            op.GetAnyOperationsAborted(out bool aborted);
            detail = $"pre=0x{sink.Flags:X} post=0x{sink.Result:X} receipt={sink.Confirmed} hr=0x{hr:X} aborted={aborted}";
            return hr >= 0 && !aborted && sink.Confirmed && !Path.Exists(path);
        }
        catch (Exception e)
        {
            detail = $"shell=0x{e.HResult:X}";
            return false;
        }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            if (op != null) Marshal.ReleaseComObject(op);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class Receipt(string path) : IProgressSink
    {
        public uint Flags;
        public int Result = Cancelled;
        public bool Confirmed;
        bool accepted;

        bool Matches(IShellItem item)
        {
            try
            {
                item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out string actual);
                return string.Equals(path, actual, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        public int PreDeleteItem(uint flags, IShellItem source)
        {
            Flags = flags;
            accepted = (flags & RecycleIfPossible) != 0 && Matches(source);
            return accepted ? 0 : Cancelled;
        }

        public int PostDeleteItem(uint flags, IShellItem source, int hr, IntPtr recycled)
        {
            Result = hr;
            Confirmed = accepted && hr >= 0 && recycled != IntPtr.Zero && Matches(source);
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => Cancelled;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int hr, IntPtr result) => 0;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name) => Cancelled;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr result) => 0;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name) => Cancelled;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr result) => 0;
        public int PreNewItem(uint flags, IntPtr dest, IntPtr name) => Cancelled;
        public int PostNewItem(uint flags, IntPtr dest, IntPtr name, IntPtr template, uint attributes, int hr, IntPtr result) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int hr, IntPtr result);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr result);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr dest, IntPtr name, int hr, IntPtr result);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem source);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem source, int hr, IntPtr recycled);
        [PreserveSig] int PreNewItem(uint flags, IntPtr dest, IntPtr name);
        [PreserveSig] int PostNewItem(uint flags, IntPtr dest, IntPtr name, IntPtr template, uint attributes, int hr, IntPtr result);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint flags, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    class FileOperation { }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        // 只列出会调用的方法签名，其余保留 COM vtable 槽位。
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow(IntPtr hwnd);
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem(IShellItem source, IShellItem target, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        void MoveItems();
        void CopyItem(IShellItem source, IShellItem target, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        void CopyItems();
        void DeleteItem(IShellItem item, [MarshalAs(UnmanagedType.Interface)] IProgressSink sink);
        void DeleteItems();
        void NewItem();
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false, ExactSpelling = true)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);
}
