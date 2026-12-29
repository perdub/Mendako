using System.Runtime.InteropServices;
using System.Text;

namespace Mendako.Services.Ingress
{
    internal static unsafe partial class ProxyEdgeNative
    {
        public const string LibraryName = "mendako_ingress";

        [LibraryImport(LibraryName, EntryPoint = "edge_start", StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint Start(
            string configJson,
            delegate* unmanaged[Cdecl]<nint, byte, byte*, nuint, void> logCallback,
            delegate* unmanaged[Cdecl]<nint, byte*, nuint, void> eventCallback,
            nint userData,
            out nint outError);

        [LibraryImport(LibraryName, EntryPoint = "edge_reload_config", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int ReloadConfig(
            nint handle,
            string configJson,
            out nint outError);

        [LibraryImport(LibraryName, EntryPoint = "edge_allow_client", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int AllowClient(
            nint handle,
            string ipStr,
            string? sniOrNull,
            ulong ttlSecs);

        [LibraryImport(LibraryName, EntryPoint = "edge_compute_ipv6_token", StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint ComputeIpv6Token(
            nint handle,
            string? sniOrNull,
            ulong unixTs);

        [LibraryImport(LibraryName, EntryPoint = "edge_compute_ipv4_target", StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint ComputeIpv4Target(
            nint handle,
            string? sniOrNull,
            ulong unixTs);

        [LibraryImport(LibraryName, EntryPoint = "edge_get_stats_json")]
        public static partial nint GetStatsJson(nint handle);

        [LibraryImport(LibraryName, EntryPoint = "edge_clear_cert_cache")]
        public static partial int ClearCertCache(nint handle);

        [LibraryImport(LibraryName, EntryPoint = "edge_list_connections_json")]
        public static partial nint ListConnectionsJson(nint handle);

        [LibraryImport(LibraryName, EntryPoint = "edge_kill_connection")]
        public static partial int KillConnection(nint handle, ulong connId);

        [LibraryImport(LibraryName, EntryPoint = "edge_set_connection_degradation", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int SetConnectionDegradation(nint handle, ulong connId, string profileJson);

        [LibraryImport(LibraryName, EntryPoint = "edge_get_roto_errors_json")]
        public static partial nint GetRotoErrorsJson(nint handle);

        [LibraryImport(LibraryName, EntryPoint = "edge_generate_ech_key_json", StringMarshalling = StringMarshalling.Utf8)]
        public static partial nint GenerateEchKeyJson(string publicName, byte configId, out nint outError);

        [LibraryImport(LibraryName, EntryPoint = "edge_stop")]
        public static partial void Stop(nint handle);

        [LibraryImport(LibraryName, EntryPoint = "edge_free_string")]
        public static partial void FreeString(nint ptr);

        public static string? ConsumeOwnedString(nint ptr)
        {
            if (ptr == 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8(ptr);
            }
            finally
            {
                FreeString(ptr);
            }
        }

        public static bool TryProbeLibrary()
        {
            var baseDir = System.AppContext.BaseDirectory;
            string[] candidates = OperatingSystem.IsWindows()
                ? ["mendako_ingress.dll", "mendako.ingress.dll", Path.Combine(baseDir, "mendako_ingress.dll")]
                : [
                    "libmendako_ingress.so",
                    "mendako_ingress",
                    Path.Combine(baseDir, "libmendako_ingress.so"),
                    Path.Combine(baseDir, "mendako.ingress.so"),
                ];

            foreach (var candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out var loaded))
                {
                    NativeLibrary.Free(loaded);
                    return true;
                }
            }

            return NativeLibrary.TryLoad(LibraryName, typeof(ProxyEdgeNative).Assembly, null, out var asmLoaded)
                && FreeAndTrue(asmLoaded);
        }

        private static bool FreeAndTrue(nint lib)
        {
            NativeLibrary.Free(lib);
            return true;
        }

        public static string ReadUtf8Slice(byte* ptr, nuint len)
        {
            if (ptr is null || len == 0)
            {
                return string.Empty;
            }

            var span = new ReadOnlySpan<byte>(ptr, checked((int)len));
            return Encoding.UTF8.GetString(span);
        }
    }
}
