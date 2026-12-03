using System.Net.Sockets;
using System.Text;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;

namespace LiveMonitor.Plugins.Douyu;

/// <summary>
/// 斗鱼弹幕客户端。使用斗鱼开放 TCP 弹幕服务器（danmuproxy.douyu.com:8601）的 STT 协议：
/// 登录（loginreq）→ 收到 loginres 后加组（joingroup，gid=-9999 海量弹幕模式）→ 循环收弹幕；
/// 收到服务端 pingreq 或每 45 秒发送一次 mrkl 心跳。
/// </summary>
public sealed class DouyuDanmakuClient : IDanmakuClient
{
    private const string DanmakuHost = "danmuproxy.douyu.com";
    private const int DanmakuPort = 8601;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan JoinGroupTimeout = TimeSpan.FromSeconds(10);

    private readonly string _roomId;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TcpClient? _tcpClient;
    private Stream? _stream;
    private Task? _receiveLoop;
    private Task? _heartbeatLoop;
    private int _state;
    private int _disconnectedRaised;
    private volatile bool _disconnectRequested;
    private bool _disposed;

    public DouyuDanmakuClient(string roomId, string? authCookie = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(roomId))
        {
            throw new ArgumentException("斗鱼房间号为空。", nameof(roomId));
        }

        var normalized = roomId.Trim();
        if (!DouyuUrlParser.IsRoomNumber(normalized))
        {
            normalized = DouyuUrlParser.ExtractRoomId(normalized);
        }

        if (!string.IsNullOrEmpty(authCookie) && (authCookie.Contains('\r') || authCookie.Contains('\n')))
        {
            throw new ArgumentException("斗鱼 Cookie 不能包含换行符。", nameof(authCookie));
        }

        // 斗鱼弹幕匿名可用，Cookie 暂不参与握手；保留参数以匹配插件契约。
        _ = authCookie;
        _roomId = normalized;
    }

    public PlatformType Platform => PlatformType.Douyu;

    public string RoomId => _roomId;

    /// <summary>
    /// 客户端生命周期令牌：<see cref="DisposeAsync"/>（经由 <see cref="DisconnectAsync"/>）取消后触发。
    /// 仅用于测试把内部收包/心跳循环挂到客户端生命周期上，验证 Dispose 能终止循环。
    /// </summary>
    internal CancellationToken ConnectionLifetimeToken => _cts.Token;

    /// <summary>
    /// 测试接缝：非空时 <see cref="ConnectAsync"/> 跳过真实 TCP 连接，直接用该双工流完成握手并启动后台循环，
    /// 以便在不联网的情况下验证调用方连接令牌生命周期与后台循环的绑定关系。
    /// </summary>
    internal Stream? ConnectionStreamOverride { get; set; }

    /// <summary>测试接缝：覆盖等待 loginres 的超时时长，默认 10 秒。</summary>
    internal TimeSpan JoinGroupTimeoutOverride { get; set; } = JoinGroupTimeout;

    public event Action<DanmakuMessage>? MessageReceived;

    public event Action<Exception?>? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {

        if (Interlocked.Exchange(ref _state, 1) != 0)
        {
            throw new InvalidOperationException("斗鱼弹幕客户端已连接或正在连接中。");
        }

        try
        {
            if (ConnectionStreamOverride is { } streamOverride)
            {
                _stream = streamOverride;
            }
            else
            {
                var tcpClient = new TcpClient();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(ConnectTimeout);
                await tcpClient.ConnectAsync(DanmakuHost, DanmakuPort, timeoutCts.Token);
                _tcpClient = tcpClient;
                _stream = tcpClient.GetStream();
            }

            await SendAsync($"type@=loginreq/roomid@={DouyuStt.Escape(_roomId)}/\0", cancellationToken);

            // 后台循环只挂客户端生命周期令牌：调用方的连接令牌只约束连接/握手，
            // 若把它链接进循环令牌，调用方超时或取消会在无感知的情况下杀死收包与心跳循环，且永久不再重连。
            Interlocked.Exchange(ref _disconnectedRaised, 0);
            _joinDeadline = DateTimeOffset.UtcNow.Add(JoinGroupTimeoutOverride);
            var lifetime = _cts.Token;
            _receiveLoop = RunReceiveLoopAsync(lifetime);
            _heartbeatLoop = RunHeartbeatLoopAsync(lifetime);
        }
        catch (Exception)
        {
            Interlocked.Exchange(ref _state, 0);
            _tcpClient?.Dispose();
            _tcpClient = null;
            _stream = null;
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        _disconnectRequested = true;
        if (Interlocked.Exchange(ref _state, 2) == 2)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        TryCloseSocket();

        var loops = new[] { _receiveLoop, _heartbeatLoop };
        try
        {
            await Task.WhenAll(loops.OfType<Task>()).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            await DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
            _sendLock.Dispose();
            try
            {
                _stream?.Dispose();
            }
            catch (Exception)
            {
            }

            _tcpClient?.Dispose();
            _tcpClient = null;
            _stream = null;
        }
    }

    private Task RunReceiveLoopAsync(CancellationToken ct) => RunReceiveLoopAsync(_stream, ct);

    /// <summary>
    /// 收包循环核心实现。生产路径传入当前连接流；测试可注入内存流/分块流，验证半包、粘包与协议防御。
    /// 传 null 时回退到 <see cref="_stream"/>，与改造前行为一致。
    /// </summary>
    internal async Task RunReceiveLoopAsync(Stream? stream, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            stream ??= _stream ?? throw new InvalidOperationException("斗鱼弹幕连接未建立。");
            var header = new byte[4];
            var joined = false;
            _joinDeadline = DateTimeOffset.UtcNow.Add(JoinGroupTimeoutOverride);

            while (!ct.IsCancellationRequested)
            {
                CancellationTokenSource? joinReadCts = null;
                var readToken = ct;
                if (!joined)
                {
                    var remaining = (_joinDeadline ?? DateTimeOffset.UtcNow.Add(JoinGroupTimeoutOverride)) - DateTimeOffset.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new TimeoutException("斗鱼弹幕登录超时（未收到 loginres）。");
                    }

                    joinReadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    joinReadCts.CancelAfter(remaining);
                    readToken = joinReadCts.Token;
                }

                bool read;
                int declared;
                byte[] rest;
                try
                {
                    read = await ReadExactAsync(stream, header, readToken);
                    if (!read)
                    {
                        // 服务端正常关闭连接（EOF）同样意味着弹幕流已不可用：必须通知上层退避重连，
                        // 否则 DanmakuManager 永远收不到 Disconnected，表现为弹幕静默断流。
                        failure = new EndOfStreamException("斗鱼弹幕服务端关闭了连接。");
                        break;
                    }

                    declared = BitConverter.ToInt32(header, 0);
                    if (declared <= 8 || declared > 1_000_000)
                    {
                        throw new InvalidDataException($"斗鱼弹幕报文长度异常：{declared}");
                    }

                    rest = new byte[declared];
                    var got = 0;
                    while (got < declared)
                    {
                        var n = await stream.ReadAsync(rest.AsMemory(got, declared - got), readToken);
                        if (n <= 0)
                        {
                            throw new IOException("斗鱼弹幕连接已断开。");
                        }

                        got += n;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && joinReadCts is not null)
                {
                    throw new TimeoutException("斗鱼弹幕登录超时（未收到 loginres）。");
                }
                finally
                {
                    joinReadCts?.Dispose();
                }

                var packet = new byte[declared + 4];
                header.CopyTo(packet, 0);
                rest.CopyTo(packet, 4);
                if (!DouyuStt.TryParsePacket(packet, packet.Length, out var type, out var payload))
                {
                    continue;
                }

                _ = type;
                var stt = DouyuStt.ParseStt(payload);
                if (!stt.TryGetValue("type", out var messageType))
                {
                    continue;
                }

                switch (messageType)
                {
                    case "loginres" when !joined:
                        joined = true;
                        await SendAsync(stream, $"type@=joingroup/rid@={DouyuStt.Escape(_roomId)}/gid@=-9999/\0", ct);
                        break;
                    case "pingreq":
                        await SendAsync(stream, "type@=mrkl/\0", ct);
                        break;
                    case "chatmsg":
                        if (stt.TryGetValue("txt", out var text) && !string.IsNullOrWhiteSpace(text))
                        {
                            var uid = stt.TryGetValue("uid", out var uidText) ? uidText : string.Empty;
                            var nick = stt.TryGetValue("nn", out var nickText) ? nickText : "未知用户";
                            RaiseMessage(uid, nick, text, false);
                        }

                        break;
                    case "dgb":
                        if (stt.TryGetValue("gfcnt", out _) || stt.TryGetValue("gfid", out _))
                        {
                            var uid = stt.TryGetValue("uid", out var giftUid) ? giftUid : string.Empty;
                            var nick = stt.TryGetValue("nn", out var giftNick) ? giftNick : "未知用户";
                            var name = stt.TryGetValue("gfid", out var giftId) ? "赠送礼物 #" + giftId : "赠送礼物";
                            RaiseMessage(uid, nick, name, true);
                        }

                        break;
                }

                if (!joined)
                {
                    // 等 loginres；超时未收到说明服务器拒绝或协议变化。
                    if (_joinDeadline is { } deadline && DateTimeOffset.UtcNow > deadline)
                    {
                        throw new TimeoutException("斗鱼弹幕登录超时（未收到 loginres）。");
                    }
                }
                else
                {
                    _joinDeadline = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            if (failure is not null)
            {
                NotifyDisconnected(failure);
            }
        }
    }

    private DateTimeOffset? _joinDeadline;

    private Task RunHeartbeatLoopAsync(CancellationToken ct) => RunHeartbeatLoopAsync(_stream, HeartbeatInterval, ct);

    /// <summary>
    /// 心跳循环核心实现。生产路径使用 45 秒间隔向当前连接流发送 mrkl；测试可注入短间隔与记录流。
    /// 传 null 流时回退到 <see cref="_stream"/>，与改造前行为一致。
    /// </summary>
    internal async Task RunHeartbeatLoopAsync(Stream? stream, TimeSpan interval, CancellationToken ct)
    {
        try
        {
            stream ??= _stream;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                await SendAsync(stream, "type@=mrkl/\0", ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // 心跳发送失败说明连接已不可用：主动触发一次断线通知（与收包循环共享单次触发保护），
            // 让上层 DanmakuManager 进入退避重连，而不是静默退出后永不重连。
            NotifyDisconnected(ex);
        }
    }

    private void RaiseMessage(string uid, string nick, string content, bool isGift)
    {
        var message = new DanmakuMessage(
            Platform: PlatformType.Douyu,
            RoomId: _roomId,
            SenderUid: uid,
            SenderName: nick,
            Content: content,
            Timestamp: DateTimeOffset.UtcNow,
            IsGiftOrSuperChat: isGift);
        MessageReceived?.Invoke(message);
    }

    /// <summary>
    /// 断线通知只触发一次：收包与心跳循环可能同时因同一故障退出；主动断开/释放不应触发。
    /// </summary>
    private void NotifyDisconnected(Exception? failure)
    {
        if (Interlocked.Exchange(ref _disconnectedRaised, 1) != 0)
        {
            return;
        }

        if (_disconnectRequested)
        {
            return;
        }

        // 关闭 Socket 唤醒另一条可能仍阻塞在读取/写入上的循环，避免残留任务悬挂。
        TryCloseSocket();
        Disconnected?.Invoke(failure);
    }

    private Task SendAsync(string payload, CancellationToken ct) => SendAsync(_stream, payload, ct);

    internal async Task SendAsync(Stream? stream, string payload, CancellationToken ct)
    {
        if (stream is null)
        {
            throw new InvalidOperationException("斗鱼弹幕连接尚未建立。");
        }

        var packet = DouyuStt.BuildPacket(payload);
        await _sendLock.WaitAsync(ct);
        try
        {
            await stream.WriteAsync(packet, ct);
            await stream.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    internal static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (n <= 0)
            {
                return false;
            }

            offset += n;
        }

        return true;
    }

    private void TryCloseSocket()
    {
        try
        {
            _stream?.Close();
        }
        catch (Exception)
        {
        }

        try
        {
            _tcpClient?.Close();
        }
        catch (Exception)
        {
        }
    }
}


