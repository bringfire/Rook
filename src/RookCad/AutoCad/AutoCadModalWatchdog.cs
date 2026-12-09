using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal static class AutoCadModalWatchdog
    {
        private const uint GwOwner = 4;
        private const uint WmGetText = 0x000D;
        private const uint SmtoAbortIfHung = 0x0002;
        private const int DefaultTotalBudgetMs = 250;
        private const int MinPerWindowTimeoutMs = 20;

        private delegate bool EnumThreadWndProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint dwThreadId, EnumThreadWndProc lpfn, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeoutW(
            IntPtr hWnd,
            uint msg,
            IntPtr wParam,
            StringBuilder lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        public static CadModalState SnapshotOwnedModals(
            IntPtr mainWindowHandle,
            bool allowTitleProbe = true,
            int maxTotalBudgetMs = DefaultTotalBudgetMs)
        {
            if (mainWindowHandle == IntPtr.Zero)
            {
                try
                {
                    mainWindowHandle = Process.GetCurrentProcess().MainWindowHandle;
                }
                catch
                {
                    mainWindowHandle = IntPtr.Zero;
                }
            }

            if (mainWindowHandle == IntPtr.Zero)
            {
                return new CadModalState
                {
                    Partial = !allowTitleProbe,
                };
            }

            var threadId = GetWindowThreadProcessId(mainWindowHandle, out _);
            if (threadId == 0)
            {
                return new CadModalState
                {
                    Partial = !allowTitleProbe,
                };
            }

            var mainEnabled = IsWindowEnabled(mainWindowHandle);
            var candidates = new List<(IntPtr Hwnd, string ClassName, bool IsDialogClass)>();

            EnumThreadWindows(threadId, (hwnd, _) =>
            {
                if (hwnd == mainWindowHandle || !IsWindowVisible(hwnd))
                {
                    return true;
                }

                var owner = GetWindow(hwnd, GwOwner);
                if (owner != mainWindowHandle)
                {
                    return true;
                }

                var className = ReadClassName(hwnd);
                var isDialogClass = string.Equals(className, "#32770", StringComparison.Ordinal);

                // Count owned Win32 dialogs (#32770) or any visible owned window
                // while the main AutoCAD frame is disabled (modal loop).
                if (isDialogClass || !mainEnabled)
                {
                    candidates.Add((hwnd, className, isDialogClass));
                }

                return true;
            }, IntPtr.Zero);

            return EvaluateOwnedWindows(
                mainEnabled,
                candidates,
                ReadWindowTextBounded,
                allowTitleProbe,
                maxTotalBudgetMs);
        }

        internal static CadModalState EvaluateOwnedWindows(
            bool mainEnabled,
            IReadOnlyList<(IntPtr Hwnd, string ClassName, bool IsDialogClass)> candidates,
            Func<IntPtr, int, (bool Ok, string Title)> titleReader,
            bool allowTitleProbe,
            int maxTotalBudgetMs = DefaultTotalBudgetMs)
        {
            var dialogs = new List<CadModalDialogInfo>(candidates.Count);
            var partial = !allowTitleProbe;
            var budgetMs = maxTotalBudgetMs > 0 ? maxTotalBudgetMs : DefaultTotalBudgetMs;
            var sw = allowTitleProbe ? Stopwatch.StartNew() : null;

            foreach (var candidate in candidates)
            {
                var title = string.Empty;
                if (allowTitleProbe)
                {
                    var remainingMs = budgetMs - (int)sw!.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        partial = true;
                    }
                    else
                    {
                        var perWindowTimeout = Math.Min(remainingMs, Math.Max(MinPerWindowTimeoutMs, remainingMs));
                        var (ok, readTitle) = titleReader(candidate.Hwnd, perWindowTimeout);
                        if (ok)
                        {
                            title = readTitle ?? string.Empty;
                        }
                        else
                        {
                            partial = true;
                        }
                    }
                }

                dialogs.Add(new CadModalDialogInfo
                {
                    HwndHex = $"0x{candidate.Hwnd.ToInt64():X}",
                    ClassName = candidate.ClassName,
                    Title = title,
                    Category = string.IsNullOrEmpty(title)
                        ? "unknown"
                        : ClassifyDialog(title, candidate.ClassName),
                });
            }

            return new CadModalState
            {
                ModalDetected = !mainEnabled,
                Partial = partial,
                Dialogs = dialogs,
            };
        }

        internal static string ClassifyDialog(string? title, string? className)
        {
            var text = title ?? string.Empty;
            if (text.IndexOf("Drawing Recovery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Recover", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "drawing_recovery";
            }

            if (text.IndexOf("Xref", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("External Reference", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Unresolved Reference", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "xref_not_found";
            }

            if (text.IndexOf("Proxy Information", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Proxy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "proxy_information";
            }

            if (text.IndexOf("Missing SHX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Specify Font", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf(".shx", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "missing_shx";
            }

            if (text.IndexOf("Save Changes", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "save_changes";
            }

            return "unknown";
        }

        private static (bool Ok, string Title) ReadWindowTextBounded(IntPtr hwnd, int timeoutMs)
        {
            var sb = new StringBuilder(256);
            var boundedTimeout = (uint)Math.Max(1, timeoutMs);
            var sent = SendMessageTimeoutW(
                hwnd,
                WmGetText,
                (IntPtr)sb.Capacity,
                sb,
                SmtoAbortIfHung,
                boundedTimeout,
                out _);
            if (sent == IntPtr.Zero)
            {
                return (false, string.Empty);
            }

            return (true, sb.ToString());
        }

        private static string ReadClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(128);
            _ = GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
    }
}
