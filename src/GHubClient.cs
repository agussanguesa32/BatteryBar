using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace BatteryBar
{
    // Client for the Logitech G HUB local API (ws://127.0.0.1:9010, subprotocol "json").
    // - Subscribes to /devices/state/changed and /battery/state/changed (BROADCAST events).
    // - Requests /devices/list on connect and every 30 s, to resync in case an event is missed.
    // - Reconnects automatically if G HUB closes or restarts (backoff 1 s -> 10 s).
    sealed class GHubClient
    {
        const string Url = "ws://127.0.0.1:9010";

        public event Action<Dictionary<string, object>> Message;
        public event Action<bool> ConnectionChanged;

        readonly CancellationTokenSource cts = new CancellationTokenSource();
        readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        volatile ClientWebSocket ws;
        bool connected;

        public GHubClient()
        {
            json.MaxJsonLength = int.MaxValue;
            json.RecursionLimit = 512;
        }

        public void Start() { Task.Run(() => Loop()); }

        public void Stop()
        {
            cts.Cancel();
            var w = ws;
            if (w != null) { try { w.Abort(); } catch { } }
        }

        public void Request(string verb, string path) { Task.Run(() => SendAsync(verb, path)); }

        async Task SendAsync(string verb, string path)
        {
            var w = ws;
            if (w == null || w.State != WebSocketState.Open) return;
            string s = "{\"msgId\":\"\",\"verb\":\"" + verb + "\",\"path\":\"" + path + "\"}";
            byte[] b = Encoding.UTF8.GetBytes(s);
            await sendLock.WaitAsync().ConfigureAwait(false);
            try { await w.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false); }
            catch { }
            finally { sendLock.Release(); }
        }

        async Task Loop()
        {
            int delay = 1000;
            while (!cts.IsCancellationRequested)
            {
                var w = new ClientWebSocket();
                try
                {
                    w.Options.AddSubProtocol("json");
                    try { w.Options.SetRequestHeader("Origin", "file://"); } catch { }
                    w.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                    using (var ct = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                    {
                        ct.CancelAfter(5000);
                        await w.ConnectAsync(new Uri(Url), ct.Token).ConfigureAwait(false);
                    }
                    ws = w;
                    delay = 1000;
                    SetConnected(true);
                    await SendAsync("SUBSCRIBE", "/devices/state/changed").ConfigureAwait(false);
                    await SendAsync("SUBSCRIBE", "/battery/state/changed").ConfigureAwait(false);
                    await SendAsync("GET", "/devices/list").ConfigureAwait(false);
                    var resync = ResyncLoop(w);
                    await ReceiveLoop(w).ConfigureAwait(false);
                }
                catch { }
                ws = null;
                try { w.Abort(); w.Dispose(); } catch { }
                SetConnected(false);
                try { await Task.Delay(delay, cts.Token).ConfigureAwait(false); } catch { }
                delay = Math.Min(delay * 2, 10000);
            }
        }

        async Task ResyncLoop(ClientWebSocket w)
        {
            while (ws == w && !cts.IsCancellationRequested)
            {
                try { await Task.Delay(30000, cts.Token).ConfigureAwait(false); } catch { return; }
                if (ws == w) await SendAsync("GET", "/devices/list").ConfigureAwait(false);
            }
        }

        async Task ReceiveLoop(ClientWebSocket w)
        {
            var buf = new byte[32768];
            var ms = new MemoryStream();
            while (w.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                var r = await w.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                string txt = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ms.SetLength(0);
                Dispatch(txt);
            }
        }

        void Dispatch(string txt)
        {
            Dictionary<string, object> o = null;
            try { o = json.DeserializeObject(txt) as Dictionary<string, object>; } catch { }
            var h = Message;
            if (o != null && h != null) h(o);
        }

        void SetConnected(bool c)
        {
            if (connected == c) return;
            connected = c;
            var h = ConnectionChanged;
            if (h != null) h(c);
        }
    }

    static class J
    {
        public static object Get(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) ? v : null;
        }
        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string k) { return Get(d, k) as Dictionary<string, object>; }
        public static string Str(Dictionary<string, object> d, string k) { var v = Get(d, k); return v == null ? null : v.ToString(); }
        public static bool Bool(Dictionary<string, object> d, string k) { var v = Get(d, k); return v is bool && (bool)v; }
        public static bool Has(Dictionary<string, object> d, string k) { return d != null && d.ContainsKey(k); }
        public static double Num(Dictionary<string, object> d, string k, double def)
        {
            var v = Get(d, k);
            if (v == null) return def;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return def; }
        }
    }
}
