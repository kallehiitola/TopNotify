using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using TopNotify.Common;
using Windows.UI.Notifications;

namespace TopNotify.Daemon
{
    public class ForegroundInterceptor : Interceptor
    {
        #region WinAPI

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const byte VK_MENU = 0x12;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;

        #endregion

        private ConcurrentDictionary<uint, string> notificationApps = new ConcurrentDictionary<uint, string>();
        private IntPtr lastForegroundWindow = IntPtr.Zero;
        private DateTime lastNotificationCenterCheck = DateTime.MinValue;

        public override bool ShouldEnable()
        {
            return Settings.ForceForegroundOnClick;
        }

        public override void Start()
        {
            if (!InterceptorManager.Instance.CanListenToNotifications)
            {
                Program.Logger.Warning($"ForceForegroundOnClick requires UserNotificationListener - proper MSIX packaging needed");
            }
            
            base.Start();
        }

        public override void OnNotification(UserNotification notification)
        {
            if (!Settings.ForceForegroundOnClick) return;

            try
            {
                notificationApps.TryAdd(notification.Id, notification.AppInfo.DisplayInfo.DisplayName);
            }
            catch (Exception ex)
            {
                Program.Logger.Error($"OnNotification error: {ex.Message}");
            }

            base.OnNotification(notification);
        }

        public override void OnNotificationRemoved(uint notificationId)
        {
            if (!Settings.ForceForegroundOnClick) return;

            if (notificationApps.TryRemove(notificationId, out string appName))
            {
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(200);
                        BringAppToForeground(appName);
                    }
                    catch (Exception ex)
                    {
                        Program.Logger.Error($"Activation error: {ex.Message}");
                    }
                });
            }

            base.OnNotificationRemoved(notificationId);
        }

        public override void Update()
        {
            if (!Settings.ForceForegroundOnClick) return;

            var foregroundWindow = GetForegroundWindow();
            
            if (foregroundWindow != lastForegroundWindow)
            {
                var actionCenter = FindWindow("Windows.UI.Core.CoreWindow", "Action Center");
                
                if (foregroundWindow != IntPtr.Zero && foregroundWindow != actionCenter && 
                    lastForegroundWindow == actionCenter &&
                    (DateTime.Now - lastNotificationCenterCheck).TotalMilliseconds > 500)
                {
                    lastNotificationCenterCheck = DateTime.Now;
                    
                    GetWindowThreadProcessId(foregroundWindow, out uint processId);
                    var process = Process.GetProcessById((int)processId);
                    
                    if (notificationApps.Values.Any(app => app.Equals(process.ProcessName, StringComparison.OrdinalIgnoreCase)))
                    {
                        Task.Run(() => ActivateWindow(foregroundWindow));
                    }
                }
                
                lastForegroundWindow = foregroundWindow;
            }

            base.Update();
        }



        private void BringAppToForeground(string appName)
        {
            IntPtr targetWindow = IntPtr.Zero;

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.ProcessName.Equals(appName, StringComparison.OrdinalIgnoreCase) ||
                        process.MainWindowTitle.Contains(appName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (process.MainWindowHandle != IntPtr.Zero)
                        {
                            targetWindow = process.MainWindowHandle;
                            break;
                        }
                    }
                }
                catch { }
            }

            if (targetWindow != IntPtr.Zero)
            {
                ActivateWindow(targetWindow);
            }
            else
            {
                Program.Logger.Warning($"Could not find window for {appName}");
            }
        }

        private void ActivateWindow(IntPtr hWnd)
        {
            if (IsIconic(hWnd))
            {
                ShowWindow(hWnd, SW_RESTORE);
                Thread.Sleep(50);
            }

            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            Thread.Sleep(10);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(30);

            uint currentThread = GetCurrentThreadId();
            uint targetThread = GetWindowThreadProcessId(hWnd, out uint processId);
            
            bool attached = false;
            if (currentThread != targetThread)
            {
                attached = AttachThreadInput(currentThread, targetThread, true);
                Thread.Sleep(10);
            }

            AllowSetForegroundWindow(processId);
            ShowWindow(hWnd, SW_SHOW);
            
            SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            Thread.Sleep(50);
            
            BringWindowToTop(hWnd);
            Thread.Sleep(10);
            SetForegroundWindow(hWnd);

            if (attached)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }

            Task.Run(async () =>
            {
                await Task.Delay(500);
                
                for (int i = 0; i < 30; i++)
                {
                    await Task.Delay(100);
                    if (GetForegroundWindow() != hWnd)
                    {
                        SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                        return;
                    }
                }
                
                SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            });
        }


        public override void Restart()
        {
            notificationApps.Clear();
            base.Restart();
        }
    }
}


