// ============================================================
// XChatSyncTriggerPlugin — Plugin Dynamics CRM 9.0 (.NET Framework 4.6.2)
//
// Tujuan:
//   Men-trigger penarikan data DM dan/atau Mention terbaru dari X ke CRM
//   secara on-demand (misalnya dari tombol Refresh pada web resource
//   xchat_inbox.html) melalui Global Custom Action ke service .NET 8
//   (SocialMediaIntegration.Chat.exe serve).
//
// Langkah Setup di Dynamics CRM:
//   1. Buat Process baru (Category: Action, Entity: None (global)):
//      - Unique Name    : bi_TwitterSyncInbox
//      - Input Argument : SyncType (Type: String, Required: No)
//                         Nilai: "DM" | "MENTION" | "ALL" (default "ALL")
//      - Activate Action tersebut.
//   2. Sertakan file ini bersama XChatReplyTriggerPlugin.cs pada proyek
//      Class Library (.NET Framework 4.6.2) dengan referensi
//      Microsoft.CrmSdk.CoreAssemblies (v9.0), lalu build & update Assembly.
//   3. Register 1 Step baru di Plugin Registration Tool:
//      - Message        : bi_TwitterSyncInbox
//      - Primary Entity : none
//      - Stage          : PostOperation
//      - Execution Mode : Synchronous (disarankan — service langsung balas
//                         202 Accepted < 50 ms sehingga tidak blocking UI,
//                         dan error koneksi langsung tampil ke pengguna)
//      - Unsecure / Secure Configuration:
//          http://<ip-atau-host-internal>:5080|<TRIGGER_API_KEY>
//        Contoh:
//          http://127.0.0.1:5080|RahasiaInternalBICARA2026
//
// Catatan:
//   - Service 'serve' sudah memiliki deduplikasi inFlight (sync:* dan
//     sync-mentions:*), sehingga klik bersamaan dari banyak agen tidak akan
//     menjalankan proses tarik data secara ganda.
//   - Tetap biarkan Task Scheduler (sync & sync-mentions) aktif sebagai
//     penarikan berkala otomatis.
// ============================================================

using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.Xrm.Sdk;

namespace SocialMediaIntegration.CrmPlugin
{
    public sealed class XChatSyncTriggerPlugin : IPlugin
    {
        private readonly string _baseUrl;
        private readonly string _apiKey;

        public XChatSyncTriggerPlugin(string unsecureConfig, string secureConfig)
        {
            var raw = !string.IsNullOrWhiteSpace(secureConfig) ? secureConfig : unsecureConfig;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parts = raw.Split(new[] { '|' }, 2);
                _baseUrl = parts[0].Trim().TrimEnd('/');
                _apiKey = parts.Length > 1 ? parts[1].Trim() : "";
            }
            else
            {
                _baseUrl = "http://127.0.0.1:5080";
                _apiKey = "";
            }
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var trace = (ITracingService)serviceProvider.GetService(typeof(ITracingService));
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

            var syncType = ReadSyncType(context);
            trace.Trace("XChatSyncTriggerPlugin dipanggil: Message={0}, SyncType={1}",
                context.MessageName, syncType);

            var endpoints = ResolveEndpoints(syncType);
            if (endpoints.Count == 0)
            {
                throw new InvalidPluginExecutionException(
                    $"Nilai SyncType tidak valid: '{syncType}'. Gunakan 'DM', 'MENTION', atau 'ALL'.");
            }

            foreach (var endpoint in endpoints)
            {
                PostTrigger(endpoint, trace);
            }
        }

        private static string ReadSyncType(IPluginExecutionContext context)
        {
            foreach (var kv in context.InputParameters)
            {
                if (string.Equals(kv.Key, "SyncType", StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                {
                    var val = kv.Value.ToString().Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(val))
                        return val;
                }
            }
            return "ALL";
        }

        private static List<string> ResolveEndpoints(string syncType)
        {
            switch (syncType)
            {
                case "DM":
                    return new List<string> { "/trigger/sync" };
                case "MENTION":
                case "MENTIONS":
                case "POST":
                    return new List<string> { "/trigger/sync-mentions" };
                case "ALL":
                    return new List<string> { "/trigger/sync", "/trigger/sync-mentions" };
                default:
                    return new List<string>();
            }
        }

        private void PostTrigger(string path, ITracingService trace)
        {
            var url = _baseUrl + path;
            trace.Trace("Triggering on-demand X sync -> {0}", url);

            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Proxy = null; // Bypass proxy/WPAD IIS agar koneksi internal ke 'serve' tidak timeout
                req.KeepAlive = false;
                req.ServicePoint.Expect100Continue = false;
                req.Timeout = 10000;
                req.ReadWriteTimeout = 10000;
                req.ContentLength = 0;
                if (!string.IsNullOrEmpty(_apiKey))
                    req.Headers["X-Api-Key"] = _apiKey;

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    trace.Trace("Sync trigger response ({0}): {1} {2}",
                        path, (int)resp.StatusCode, resp.StatusDescription);
                }
            }
            catch (WebException wex)
            {
                var detail = wex.Message;
                if (wex.Response is HttpWebResponse errResp)
                {
                    detail = $"HTTP {(int)errResp.StatusCode} {errResp.StatusDescription}";
                    errResp.Dispose();
                }
                trace.Trace("Sync trigger HTTP gagal ({0}): {1}", path, detail);
                throw new InvalidPluginExecutionException(
                    $"Gagal memicu penarikan data X ({path}): {detail}", wex);
            }
            catch (Exception ex)
            {
                trace.Trace("Sync trigger gagal ({0}): {1}", path, ex.Message);
                throw new InvalidPluginExecutionException(
                    $"Gagal memicu penarikan data X ({path}): {ex.Message}", ex);
            }
        }
    }
}
