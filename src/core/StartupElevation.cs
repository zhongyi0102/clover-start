using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>一次性 UAC 辅助进程；IPC 不写请求文件，不接受任意命令或注册表路径。</summary>
    static class StartupElevation
    {
        internal sealed class Request
        {
            public StartupManager.Entry Expected;
            public bool Enabled;
            public ManagedStartup.Plan Plan;
            public bool RemoveOwned;
        }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint length);
        internal static string ProcessUserSid(uint pid, out string executable)
        {
            IntPtr process = OpenProcess(0x1000, false, pid), token = IntPtr.Zero;
            if (process == IntPtr.Zero) throw new IOException("无法核对请求进程身份。");
            try
            {
                StringBuilder path = new StringBuilder(32768); uint length = (uint)path.Capacity;
                if (!QueryFullProcessImageName(process, 0, path, ref length) || !OpenProcessToken(process, 8, out token))
                    throw new IOException("无法读取请求进程路径或账户身份。");
                executable = path.ToString();
                using (WindowsIdentity identity = new WindowsIdentity(token)) return identity.User.Value;
            }
            finally { if (token != IntPtr.Zero) CloseHandle(token); CloseHandle(process); }
        }
        internal static bool RequestMatchesAccount(Request request, string authenticatedSid)
        {
            return request != null && !string.IsNullOrEmpty(authenticatedSid)
                && (request.Expected == null || request.Expected.UserSid == authenticatedSid)
                && (request.Plan == null || request.Plan.UserSid == authenticatedSid);
        }
        internal static StartupManager.Result ChangeAuthorized(Request request, string authenticatedSid, string executingSid,
            bool administrator, StartupManager.IPlatform platform)
        {
            if (!administrator || !RequestMatchesAccount(request, authenticatedSid)
                || request.Plan != null || request.RemoveOwned
                || !WindowsStartupPlatform.CanAccessAccount(request.Expected, authenticatedSid, executingSid, administrator))
                return new StartupManager.Result { Message = "授权账户或来源不在允许范围，未执行修改。" };
            return StartupManager.Change(platform, request.Expected, request.Enabled);
        }
        internal static void WriteMessage(Stream stream, object value)
        {
            byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(value));
            if (data.Length > 512 * 1024) throw new IOException("授权消息过大。");
            BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(data.Length); writer.Write(data); writer.Flush();
        }
        internal static T ReadMessage<T>(Stream stream)
        {
            BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, true);
            int length = reader.ReadInt32();
            if (length <= 0 || length > 512 * 1024) throw new IOException("授权消息大小无效。");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException("授权消息不完整。");
            return new JavaScriptSerializer { MaxJsonLength = 512 * 1024 }.Deserialize<T>(Encoding.UTF8.GetString(bytes));
        }
        internal static NamedPipeServerStream CreateAuthorizationPipe(string pipeName)
        {
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
        }
        internal static Task BeginConnection(NamedPipeServerStream pipe)
        {
            // Framework owns the APM wait handle through EndWaitForConnection.
            // Never dispose AsyncWaitHandle before that completion has run.
            Task connect = pipe.WaitForConnectionAsync();
            // Launch failure / timeout disposes the pipe with a connection pending.
            // Observe that later fault without waiting indefinitely or killing a peer.
            connect.ContinueWith(delegate(Task ended) { Exception observed = ended.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return connect;
        }
        internal static void CompleteConnection(NamedPipeServerStream pipe, Task connect, int expectedPid, int timeoutMs)
        {
            if (!connect.Wait(timeoutMs)) throw new TimeoutException("授权连接超时；未发送修改请求。");
            connect.GetAwaiter().GetResult();
            uint clientPid;
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out clientPid) || clientPid != expectedPid)
                throw new IOException("授权连接身份不匹配；未发送修改请求。");
        }
        internal static string AuthenticatedServerSid(NamedPipeClientStream pipe)
        {
            uint serverPid;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out serverPid)) throw new IOException("无法核对授权服务进程。");
            string serverPath;
            string requestingSid = ProcessUserSid(serverPid, out serverPath);
            using (Process server = Process.GetProcessById((int)serverPid))
            using (Process self = Process.GetCurrentProcess())
                if (server.SessionId != self.SessionId || !string.Equals(serverPath, self.MainModule.FileName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("授权服务会话或程序身份不匹配。");
            return requestingSid;
        }
        internal static StartupManager.Result Change(string executable, StartupManager.Entry expected, bool enabled, ManagedStartup.Plan plan = null, bool removeOwned = false)
        {
            bool requestSent = false;
            try
            {
                string pipeName = "CloverStart.Startup." + Guid.NewGuid().ToString("N");
                using (NamedPipeServerStream pipe = CreateAuthorizationPipe(pipeName))
                {
                    Task connect = BeginConnection(pipe);
                    using (Process helper = Process.Start(new ProcessStartInfo(executable, "--startup-change " + pipeName)
                    { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                    {
                        if (helper == null) throw new IOException("授权进程未启动。");
                        CompleteConnection(pipe, connect, helper.Id, 60000);
                        WriteMessage(pipe, new Request { Expected = expected, Enabled = enabled, Plan = plan, RemoveOwned = removeOwned });
                        requestSent = true;
                        // 接收有界等待；超时不声称失败无改动，也不杀正在核对的辅助进程。
                        System.Threading.Tasks.Task<StartupManager.Result> read = System.Threading.Tasks.Task.Run(delegate { return ReadMessage<StartupManager.Result>(pipe); });
                        if (!read.Wait(60000)) return new StartupManager.Result { Unconfirmed = true, Message = "授权结果未确认，请刷新或在系统工具中核对，不要重复操作。" };
                        StartupManager.Result result = read.Result;
                        Log.Info("自启授权结果：成功=" + result.Success + "，权限不足=" + result.AccessDenied + "，未确认=" + result.Unconfirmed + "；" + result.Message);
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                System.ComponentModel.Win32Exception w = ex as System.ComponentModel.Win32Exception;
                bool canceled = w != null && w.NativeErrorCode == 1223;
                string message = canceled ? "已取消授权；未发送修改请求。" : requestSent ? "授权结果未确认，请刷新核对：" + ex.GetBaseException().Message
                    : "授权连接失败，未发送修改请求：" + ex.GetBaseException().Message;
                Log.Warn("自启授权：" + message);
                return new StartupManager.Result { Message = message, Unconfirmed = requestSent && !canceled };
            }
        }
        internal static int RunHelper(string pipeName)
        {
            if (pipeName == null || !System.Text.RegularExpressions.Regex.IsMatch(pipeName, "^CloverStart\\.Startup\\.[0-9a-f]{32}$")) return 2;
            try
            {
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    pipe.Connect(15000);
                    string requestingSid = AuthenticatedServerSid(pipe);
                    System.Threading.Tasks.Task<Request> pending = System.Threading.Tasks.Task.Run(delegate { return ReadMessage<Request>(pipe); });
                    if (!pending.Wait(15000)) return 2;
                    Request request = pending.Result;
                    StartupManager.Result result;
                    if (!RequestMatchesAccount(request, requestingSid)) result = new StartupManager.Result { Message = "请求快照账户与管道请求进程不匹配，未执行修改。" };
                    else if (requestingSid != WindowsIdentity.GetCurrent().User.Value
                        && (request.Plan != null || request.RemoveOwned || !WindowsStartupPlatform.CanAccessAccount(request.Expected, requestingSid, WindowsIdentity.GetCurrent().User.Value, true)))
                        result = new StartupManager.Result { Message = "当前使用另一管理员账户授权；仅支持机器级 Run／公共启动文件夹。私人启动项、计划任务及归位策略未修改，请由原账户管理员核对。" };
                    else if (request.Plan != null)
                    {
                        using (Process self = Process.GetCurrentProcess())
                            if (!string.Equals(request.Plan.Runner, self.MainModule.FileName, StringComparison.OrdinalIgnoreCase)) return 2;
                        result = request.Expected == null ? ManagedStartup.Add(new ManagedStartup.WindowsPlatform(), request.Plan)
                            : ManagedStartup.Update(new ManagedStartup.WindowsPlatform(), request.Expected, request.Plan);
                    }
                    else if (request.RemoveOwned) result = ManagedStartup.Remove(new ManagedStartup.WindowsPlatform(), request.Expected);
                    else result = ChangeAuthorized(request, requestingSid, WindowsIdentity.GetCurrent().User.Value,
                        true, new WindowsStartupPlatform(requestingSid, true));
                    WriteMessage(pipe, result);
                    return result.Success ? 0 : 1;
                }
            }
            catch { return 1; }
        }
    }
}
