using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.Core.Services;

/// <summary>
/// Pure C# zero-dependency Discord Rich Presence IPC client (Feature 8).
/// Connects strictly on-demand via Windows named pipes (discord-ipc-0..9) ONLY when
/// EnableDiscordRichPresence is ON and a game starts, fails silently if Discord is not running,
/// and disconnects/disposes the pipe immediately on game exit (zero background threads or polling).
/// </summary>
public sealed class DiscordRpcService : IDiscordRpcService
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<int, CancellationToken, Task<Stream?>> _pipeOpener;
    private readonly IDiscoveryLogger? _logger;
    private Stream? _pipe;
    private string? _connectedClientId;
    private bool _disposed;

    public bool IsConnected => _pipe is not null;
    public string? ActiveGameId { get; private set; }

    public DiscordRpcService(
        IDiscoveryLogger? logger = null,
        Func<int, CancellationToken, Task<Stream?>>? pipeOpener = null)
    {
        _logger = logger;
        _pipeOpener = pipeOpener ?? DefaultOpenNamedPipeAsync;
    }

    public static string? ResolveClientId(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.DiscordClientIdOverride))
        {
            return settings.DiscordClientIdOverride.Trim();
        }
        return ArtworkSecrets.GetEmbeddedDiscordClientId();
    }

    public async Task SetPlayingAsync(
        Game game,
        AppSettings settings,
        DateTime startedUtc,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || game is null || settings is null || !settings.EnableDiscordRichPresence)
        {
            return;
        }

        string? clientId = ResolveClientId(settings);
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            if (_pipe is null || !string.Equals(_connectedClientId, clientId, StringComparison.Ordinal))
            {
                await ClosePipeLockedAsync().ConfigureAwait(false);
                if (!await ConnectAndHandshakeLockedAsync(clientId, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }

            long unixStart = new DateTimeOffset(startedUtc.ToUniversalTime()).ToUnixTimeSeconds();
            var payload = new SetActivityEnvelope
            {
                Cmd = "SET_ACTIVITY",
                Nonce = Guid.NewGuid().ToString("N"),
                Args = new SetActivityArgs
                {
                    Pid = Environment.ProcessId,
                    Activity = new DiscordActivityPayload
                    {
                        Details = $"Playing {game.Title}",
                        State = "Launched via GameShelf",
                        Timestamps = settings.DiscordShowElapsedTime
                            ? new DiscordTimestamps { Start = unixStart }
                            : null
                    }
                }
            };

            string json = JsonSerializer.Serialize(payload, JsonOpts);
            await WriteFrameAsync(_pipe!, OpFrame, json, cancellationToken).ConfigureAwait(false);
            ActiveGameId = game.Id;
        }
        catch (Exception ex)
        {
            _logger?.LogInfo("DiscordRpc", $"Discord presence skipped: {ex.Message}");
            await ClosePipeLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAndDisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_pipe is not null)
            {
                try
                {
                    var clearPayload = new ClearActivityEnvelope
                    {
                        Cmd = "SET_ACTIVITY",
                        Nonce = Guid.NewGuid().ToString("N"),
                        Args = new ClearActivityArgs { Pid = Environment.ProcessId, Activity = null }
                    };
                    string json = JsonSerializer.Serialize(clearPayload);
                    await WriteFrameAsync(_pipe, OpFrame, json, cancellationToken).ConfigureAwait(false);
                    await WriteFrameAsync(_pipe, OpClose, "{}", cancellationToken).ConfigureAwait(false);
                }
                catch { }
            }

            await ClosePipeLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> ConnectAndHandshakeLockedAsync(string clientId, CancellationToken ct)
    {
        for (int slot = 0; slot <= 9; slot++)
        {
            ct.ThrowIfCancellationRequested();
            Stream? stream = null;
            try
            {
                stream = await _pipeOpener(slot, ct).ConfigureAwait(false);
                if (stream is null) continue;

                string handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
                await WriteFrameAsync(stream, OpHandshake, handshake, ct).ConfigureAwait(false);

                // Best-effort read handshake READY response with short timeout
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(1200);
                _ = await TryReadFrameAsync(stream, readCts.Token).ConfigureAwait(false);

                _pipe = stream;
                _connectedClientId = clientId;
                return true;
            }
            catch
            {
                try { stream?.Dispose(); } catch { }
            }
        }

        return false;
    }

    private async Task ClosePipeLockedAsync()
    {
        ActiveGameId = null;
        _connectedClientId = null;
        if (_pipe is not null)
        {
            try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            _pipe = null;
        }
    }

    internal static byte[] EncodeFrame(int opcode, string jsonPayload)
    {
        byte[] body = Encoding.UTF8.GetBytes(jsonPayload ?? "{}");
        byte[] buffer = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), body.Length);
        Buffer.BlockCopy(body, 0, buffer, 8, body.Length);
        return buffer;
    }

    internal static bool TryDecodeFrame(ReadOnlySpan<byte> data, out int opcode, out string json)
    {
        opcode = 0;
        json = string.Empty;
        if (data.Length < 8) return false;
        opcode = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(0, 4));
        int length = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
        if (length < 0 || data.Length < 8 + length) return false;
        json = Encoding.UTF8.GetString(data.Slice(8, length));
        return true;
    }

    private static async Task WriteFrameAsync(Stream stream, int opcode, string json, CancellationToken ct)
    {
        byte[] frame = EncodeFrame(opcode, json);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(int Opcode, string Json)?> TryReadFrameAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[8];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        int op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (len < 0 || len > 1024 * 1024) return null;
        byte[] body = new byte[len];
        if (len > 0 && !await ReadExactAsync(stream, body, ct).ConfigureAwait(false)) return null;
        return (op, Encoding.UTF8.GetString(body));
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    private static async Task<Stream?> DefaultOpenNamedPipeAsync(int slot, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", $"discord-ipc-{slot}", PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(250, ct).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        ActiveGameId = null;
        _gate.Dispose();
    }

    private sealed class SetActivityEnvelope
    {
        [JsonPropertyName("cmd")] public string Cmd { get; set; } = "SET_ACTIVITY";
        [JsonPropertyName("args")] public SetActivityArgs Args { get; set; } = new();
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    }

    private sealed class SetActivityArgs
    {
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("activity")] public DiscordActivityPayload Activity { get; set; } = new();
    }

    private sealed class DiscordActivityPayload
    {
        [JsonPropertyName("details")] public string Details { get; set; } = string.Empty;
        [JsonPropertyName("state")] public string State { get; set; } = string.Empty;
        [JsonPropertyName("timestamps")] public DiscordTimestamps? Timestamps { get; set; }
    }

    private sealed class DiscordTimestamps
    {
        [JsonPropertyName("start")] public long Start { get; set; }
    }

    private sealed class ClearActivityEnvelope
    {
        [JsonPropertyName("cmd")] public string Cmd { get; set; } = "SET_ACTIVITY";
        [JsonPropertyName("args")] public ClearActivityArgs Args { get; set; } = new();
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
    }

    private sealed class ClearActivityArgs
    {
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("activity")] public object? Activity { get; set; }
    }
}
