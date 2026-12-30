using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceInput.Ipc;

/// <summary>
/// Named Pipe binary message types matching docs/ipc-protocol.md and worker/ipc/protocol.py.
/// </summary>
public enum MsgType : byte
{
    // C# Front-End -> Python Worker
    AudioChunk = 0x01,
    Final = 0x02,
    Cancel = 0x03,
    ReloadHotwords = 0x04,
    Shutdown = 0x05,

    // Python Worker -> C# Front-End
    Ready = 0x81,
    Result = 0x82,
    Error = 0x83,
}

public sealed class IpcProtocolException : Exception
{
    public IpcProtocolException(string message) : base(message) { }
    public IpcProtocolException(string message, Exception inner) : base(message, inner) { }
}

public readonly record struct IpcFrame(MsgType Type, uint TaskId, byte[] Payload)
{
    public static IpcFrame Empty(MsgType type, uint taskId = 0) => new(type, taskId, []);
}

public sealed record ReadyPayload
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("load_ms")]
    public double LoadMs { get; init; }

    [JsonPropertyName("warmup_ms")]
    public double WarmupMs { get; init; }

    [JsonPropertyName("reload_ms")]
    public double ReloadMs { get; init; }

    [JsonPropertyName("hotword_count")]
    public int HotwordCount { get; init; }

    [JsonPropertyName("rule_count")]
    public int RuleCount { get; init; }
}

public sealed record ResultPayload
{
    [JsonPropertyName("text_normal")]
    public string TextNormal { get; init; } = string.Empty;

    [JsonPropertyName("text_stripped")]
    public string TextStripped { get; init; } = string.Empty;

    [JsonPropertyName("audio_duration_sec")]
    public double AudioDurationSec { get; init; }

    [JsonPropertyName("asr_ms")]
    public double AsrMs { get; init; }

    [JsonPropertyName("postprocess_ms")]
    public double PostprocessMs { get; init; }

    [JsonPropertyName("final_latency_ms")]
    public double FinalLatencyMs { get; init; }
}

public sealed record ErrorPayload
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Binary &lt;BII frame serializer/deserializer (9-byte header + length-prefixed payload).
/// </summary>
public static class IpcProtocol
{
    public const int HeaderSize = 9;
    public const int MaxPayloadBytes = 8 * 1024 * 1024;

    public static bool IsValidMsgType(byte raw) => raw is
        (byte)MsgType.AudioChunk or
        (byte)MsgType.Final or
        (byte)MsgType.Cancel or
        (byte)MsgType.ReloadHotwords or
        (byte)MsgType.Shutdown or
        (byte)MsgType.Ready or
        (byte)MsgType.Result or
        (byte)MsgType.Error;

    public static byte[] EncodeFrame(in IpcFrame frame)
    {
        byte[] payload = frame.Payload ?? [];
        if (payload.Length > MaxPayloadBytes)
        {
            throw new IpcProtocolException(
                $"Frame payload length {payload.Length} exceeds maximum {MaxPayloadBytes} bytes.");
        }

        byte[] buffer = new byte[HeaderSize + payload.Length];
        buffer[0] = (byte)frame.Type;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1, 4), frame.TaskId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(5, 4), (uint)payload.Length);
        if (payload.Length > 0)
        {
            payload.CopyTo(buffer, HeaderSize);
        }
        return buffer;
    }

    public static (MsgType Type, uint TaskId, int Length) ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length != HeaderSize)
        {
            throw new IpcProtocolException($"Expected {HeaderSize}-byte header, got {header.Length}.");
        }

        byte rawType = header[0];
        if (!IsValidMsgType(rawType))
        {
            throw new IpcProtocolException($"Unknown IPC message type: 0x{rawType:X2}.");
        }

        uint taskId = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(1, 4));
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(5, 4));
        if (length > MaxPayloadBytes)
        {
            throw new IpcProtocolException(
                $"Frame payload length {length} exceeds maximum {MaxPayloadBytes} bytes.");
        }

        return ((MsgType)rawType, taskId, (int)length);
    }

    public static T DecodeJsonPayload<T>(ReadOnlySpan<byte> payload) where T : class
    {
        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(payload);
            return parsed ?? throw new IpcProtocolException("JSON payload deserialized to null.");
        }
        catch (IpcProtocolException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IpcProtocolException($"Failed to decode JSON payload: {ex.GetType().Name}.", ex);
        }
    }
}
