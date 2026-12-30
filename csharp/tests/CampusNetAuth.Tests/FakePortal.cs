using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CampusNetAuth.Tests;

/// <summary>
/// 极简假门户：在 127.0.0.1:0 上监听，按 (方法, 路径+查询) 返回预设响应。
/// 只实现本程序会用到的 HTTP/1.1 子集（请求行 + Content-Length 正文 + 固定关闭连接），
/// 因此不依赖 HttpListener 的 URL ACL，受限环境也能跑。
/// </summary>
internal sealed class FakePortal : IDisposable
{
    public sealed record Reply(int Status, string Body = "", string? Location = null,
        string ContentType = "text/html; charset=utf-8");

    private readonly TcpListener _listener;
    private readonly Func<string, string, Reply?> _route;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public List<string> Hits { get; } = new();
    public int HitCount
    {
        get { lock (Hits) return Hits.Count; }
    }
    public void ClearHits()
    {
        lock (Hits) Hits.Clear();
    }

    /// <summary>随机端口（最常用）。</summary>
    public FakePortal(Func<string, string, Reply?> route) : this(0, route)
    {
    }

    /// <summary>指定端口：用于"先关后开"的可达性切换（port=0 表示随机）。</summary>
    public FakePortal(int port, Func<string, string, Reply?> route)
    {
        _route = route;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    /// <summary>先占一个端口再关掉，得到"当前无人监听"的端口号。</summary>
    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                var head = ReadHead(stream);
                if (head == null) return;
                var firstLine = head.Split("\r\n")[0];
                var parts = firstLine.Split(' ');
                if (parts.Length < 2) return;
                var method = parts[0];
                var path = parts[1];
                var headers = ParseHeaders(head);
                if (int.TryParse(headers.GetValueOrDefault("Content-Length", "0"), out var len) && len > 0)
                {
                    var body = new byte[len];
                    var read = 0;
                    while (read < len)
                    {
                        var n = stream.Read(body, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                }
                lock (Hits) Hits.Add(method + " " + path);

                var reply = _route(method, path);
                var bodyBytes = Encoding.UTF8.GetBytes(reply?.Body ?? "");
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append(reply?.Status ?? 404).Append(" X\r\n");
                sb.Append("Content-Type: ").Append(reply?.ContentType ?? "text/plain").Append("\r\n");
                if (reply?.Location != null) sb.Append("Location: ").Append(reply.Location).Append("\r\n");
                sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
                sb.Append("Connection: close\r\n\r\n");
                var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
                stream.Write(headBytes, 0, headBytes.Length);
                stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();
            }
        }
        catch
        {
            // 测试服务器：单个连接异常不影响其余请求
        }
    }

    private static string? ReadHead(NetworkStream stream)
    {
        var buffer = new List<byte>(512);
        var tail = 0;
        while (buffer.Count < 16 * 1024)
        {
            var b = stream.ReadByte();
            if (b < 0) return buffer.Count > 0 ? Encoding.ASCII.GetString(buffer.ToArray()) : null;
            buffer.Add((byte)b);
            tail = (byte)b == '\n' && tail >= 0
                ? (buffer.Count >= 4
                    && buffer[^2] == '\r' && buffer[^3] == '\n' && buffer[^4] == '\r' ? 4 : 0)
                : 0;
            if (tail == 4)
                return Encoding.ASCII.GetString(buffer.ToArray());
        }
        return null;
    }

    private static Dictionary<string, string> ParseHeaders(string head)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Split("\r\n").Skip(1))
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            result[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
