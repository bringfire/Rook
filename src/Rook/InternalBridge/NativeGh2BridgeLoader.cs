using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Rhino;

namespace Rook.InternalBridge
{
    /// <summary>
    /// Dynamically loads Rook.Gh2.dll on Rhino 9+ (.NET 8+) and registers its
    /// callback with RookNative's optional GH2 ABI (v1). Zero compile-time GH2
    /// references are kept in Rook.csproj so net48 / Rhino 8 builds remain isolated.
    /// </summary>
    public static class NativeGh2BridgeLoader
    {
        private const uint Gh2BridgeAbiVersion = 1;
        private const string ModuleFileName = "Rook.Gh2.dll";
        private const string EntryTypeName = "Rook.Gh2.Gh2BridgeEntry";
        private const string DispatchMethodName = "Dispatch";
        private const string ShutdownMethodName = "Shutdown";

        private static readonly object Sync = new();
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private static readonly NativeGh2BridgeCallback DispatchTrampoline = HandleGh2Dispatch;

        private static bool _isRegistered;
        private static bool _loadErrorLogged;
        private static RegisterGh2BridgeDelegate? _registerBridge;
        private static ClearGh2BridgeDelegate? _clearBridge;
        private static Gh2DispatchEntryDelegate? _managedDispatch;
        private static Action? _managedShutdown;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int NativeGh2BridgeCallback(
            IntPtr requestJsonUtf8,
            int requestJsonLength,
            IntPtr responseJsonUtf8,
            int responseJsonCapacity,
            IntPtr responseJsonLength,
            IntPtr httpStatusCode);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int RegisterGh2BridgeDelegate(ref NativeGh2BridgeRegistration registration);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ClearGh2BridgeDelegate();

        private delegate string Gh2DispatchEntryDelegate(string requestJson, int maxResponseBytes, out int statusCode);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeGh2BridgeRegistration
        {
            public uint StructSize;
            public uint Version;
            public IntPtr Gh2Dispatch;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        public static bool IsHostSupported()
        {
            try
            {
                return Environment.Version.Major >= 8 && RhinoApp.ExeVersion >= 9;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryRegister()
        {
            if (!IsHostSupported())
            {
                return false;
            }

            lock (Sync)
            {
                if (_isRegistered)
                {
                    return true;
                }

                if (!TryLoadManagedEntry(out var dispatch, out var shutdown))
                {
                    return false;
                }

                if (!TryResolveNativeExports(out var registerBridge, out var clearBridge))
                {
                    return false;
                }

                _managedDispatch = dispatch;
                _managedShutdown = shutdown;

                var registration = new NativeGh2BridgeRegistration
                {
                    StructSize = (uint)Marshal.SizeOf<NativeGh2BridgeRegistration>(),
                    Version = Gh2BridgeAbiVersion,
                    Gh2Dispatch = Marshal.GetFunctionPointerForDelegate(DispatchTrampoline),
                };

                var rc = registerBridge(ref registration);
                if (rc != 0)
                {
                    _managedDispatch = null;
                    _managedShutdown = null;
                    if (!_loadErrorLogged)
                    {
                        RhinoApp.WriteLine($"Rook: native GH2 bridge registration failed ({rc}).");
                        _loadErrorLogged = true;
                    }
                    return false;
                }

                _registerBridge = registerBridge;
                _clearBridge = clearBridge;
                _isRegistered = true;
                return true;
            }
        }

        public static void ClearRegistration()
        {
            Action? shutdown;
            ClearGh2BridgeDelegate? clearBridge;

            lock (Sync)
            {
                clearBridge = _clearBridge;
                shutdown = _managedShutdown;
                _isRegistered = false;
                _registerBridge = null;
                _clearBridge = null;
            }

            try
            {
                clearBridge?.Invoke();
            }
            finally
            {
                lock (Sync)
                {
                    _managedDispatch = null;
                    _managedShutdown = null;
                }
                shutdown?.Invoke();
            }
        }

        private static bool TryLoadManagedEntry(
            out Gh2DispatchEntryDelegate dispatch,
            out Action? shutdown)
        {
            dispatch = null!;
            shutdown = null;

            foreach (var candidatePath in ResolveCandidatePaths())
            {
                if (!File.Exists(candidatePath))
                {
                    continue;
                }

                try
                {
                    var asm = Assembly.LoadFrom(candidatePath);
                    var entryType = asm.GetType(EntryTypeName, throwOnError: false);
                    if (entryType == null)
                    {
                        continue;
                    }

                    var dispatchMethod = entryType.GetMethod(
                        DispatchMethodName,
                        BindingFlags.Public | BindingFlags.Static,
                        binder: null,
                        types: new[] { typeof(string), typeof(int), typeof(int).MakeByRefType() },
                        modifiers: null);
                    if (dispatchMethod == null)
                    {
                        continue;
                    }

                    dispatch = (Gh2DispatchEntryDelegate)Delegate.CreateDelegate(
                        typeof(Gh2DispatchEntryDelegate),
                        dispatchMethod);

                    var shutdownMethod = entryType.GetMethod(
                        ShutdownMethodName,
                        BindingFlags.Public | BindingFlags.Static,
                        binder: null,
                        types: Type.EmptyTypes,
                        modifiers: null);
                    if (shutdownMethod != null)
                    {
                        shutdown = (Action)Delegate.CreateDelegate(typeof(Action), shutdownMethod);
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    if (!_loadErrorLogged)
                    {
                        RhinoApp.WriteLine($"Rook: failed loading {candidatePath}: {ex.GetType().Name}: {ex.Message}");
                        _loadErrorLogged = true;
                    }
                }
            }

            return false;
        }

        private static IReadOnlyList<string> ResolveCandidatePaths()
        {
            var results = new List<string>();
            var rookDir = Path.GetDirectoryName(typeof(NativeGh2BridgeLoader).Assembly.Location);
            if (!string.IsNullOrWhiteSpace(rookDir))
            {
                results.Add(Path.Combine(rookDir, ModuleFileName));
                results.Add(Path.Combine(rookDir, "net8.0", ModuleFileName));
            }

            var nativeModule = Process.GetCurrentProcess()
                .Modules
                .Cast<ProcessModule>()
                .FirstOrDefault(m => string.Equals(m.ModuleName, "RookNative.rhp", StringComparison.OrdinalIgnoreCase));
            var nativeDir = nativeModule?.FileName is string nativePath
                ? Path.GetDirectoryName(nativePath)
                : null;
            if (!string.IsNullOrWhiteSpace(nativeDir))
            {
                results.Add(Path.Combine(nativeDir, "net8.0", ModuleFileName));
                results.Add(Path.Combine(nativeDir, ModuleFileName));
            }

            return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool TryResolveNativeExports(
            out RegisterGh2BridgeDelegate registerBridge,
            out ClearGh2BridgeDelegate clearBridge)
        {
            registerBridge = null!;
            clearBridge = null!;

            var module = Process.GetCurrentProcess()
                .Modules
                .Cast<ProcessModule>()
                .FirstOrDefault(m => string.Equals(m.ModuleName, "RookNative.rhp", StringComparison.OrdinalIgnoreCase));
            if (module == null || module.BaseAddress == IntPtr.Zero)
            {
                return false;
            }

            var registerPtr = GetProcAddress(module.BaseAddress, "RookRegisterGh2Bridge");
            var clearPtr = GetProcAddress(module.BaseAddress, "RookClearGh2Bridge");
            if (registerPtr == IntPtr.Zero || clearPtr == IntPtr.Zero)
            {
                return false;
            }

            registerBridge = Marshal.GetDelegateForFunctionPointer<RegisterGh2BridgeDelegate>(registerPtr);
            clearBridge = Marshal.GetDelegateForFunctionPointer<ClearGh2BridgeDelegate>(clearPtr);
            return true;
        }

        private static int HandleGh2Dispatch(
            IntPtr requestJsonUtf8,
            int requestJsonLength,
            IntPtr responseJsonUtf8,
            int responseJsonCapacity,
            IntPtr responseJsonLength,
            IntPtr httpStatusCode)
        {
            var dispatch = _managedDispatch;
            if (dispatch == null)
            {
                return WriteUtf8Response(
                    responseJsonUtf8,
                    responseJsonCapacity,
                    responseJsonLength,
                    httpStatusCode,
                    SerializeError("gh2_bridge_not_registered", "GH2 managed bridge is not loaded."),
                    503);
            }

            try
            {
                var requestJson = ReadUtf8(requestJsonUtf8, requestJsonLength);
                var usableCapacity = responseJsonCapacity > 1 ? responseJsonCapacity - 1 : 0;
                var responseJson = dispatch(requestJson, usableCapacity, out var statusCode);
                return WriteUtf8Response(
                    responseJsonUtf8,
                    responseJsonCapacity,
                    responseJsonLength,
                    httpStatusCode,
                    responseJson,
                    statusCode == 0 ? 200 : statusCode);
            }
            catch (Exception ex)
            {
                return WriteUtf8Response(
                    responseJsonUtf8,
                    responseJsonCapacity,
                    responseJsonLength,
                    httpStatusCode,
                    SerializeError("internal_error", $"GH2 dispatch failed: {ex.Message}"),
                    500);
            }
        }

        private static string ReadUtf8(IntPtr requestJsonUtf8, int requestJsonLength)
        {
            if (requestJsonUtf8 == IntPtr.Zero || requestJsonLength <= 0)
            {
                return "{}";
            }

            var buffer = new byte[requestJsonLength];
            Marshal.Copy(requestJsonUtf8, buffer, 0, requestJsonLength);
            return Encoding.UTF8.GetString(buffer);
        }

        private static int WriteUtf8Response(
            IntPtr responseJsonUtf8,
            int responseJsonCapacity,
            IntPtr responseJsonLength,
            IntPtr httpStatusCode,
            string json,
            int statusCode)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\0");
            var finalStatusCode = statusCode;

            if (responseJsonUtf8 != IntPtr.Zero && responseJsonCapacity < bytes.Length)
            {
                var fallback = SerializeError(
                    "response_item_exceeds_byte_budget",
                    $"Response payload of {bytes.Length - 1} bytes exceeds native GH2 buffer capacity of {Math.Max(0, responseJsonCapacity - 1)} bytes.",
                    "Reduce 'max_bytes' up to 900000, lower 'max_items_per_twig', or narrow selectors/filters.");
                bytes = Encoding.UTF8.GetBytes(fallback + "\0");
                finalStatusCode = 413;
            }

            if (httpStatusCode != IntPtr.Zero)
            {
                Marshal.WriteInt32(httpStatusCode, finalStatusCode);
            }

            if (responseJsonLength != IntPtr.Zero)
            {
                Marshal.WriteInt32(responseJsonLength, bytes.Length - 1);
            }

            if (responseJsonUtf8 == IntPtr.Zero || responseJsonCapacity < bytes.Length)
            {
                return -2;
            }

            Marshal.Copy(bytes, 0, responseJsonUtf8, bytes.Length);
            return 0;
        }

        private static string SerializeError(
            string errorCode,
            string message,
            string nextAction = "Call gh2_status to inspect GH2 bridge and document state.")
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                data = new
                {
                    error = errorCode,
                    message,
                    changed = false,
                    nextAction,
                },
            }, JsonOptions);
        }
    }
}
