using System.Buffers.Binary;

namespace PhoneBox.Agent;

/// <summary>
/// 给旧手机（小米3 / Android 7 / WebView 88）用的“轻量听音”转换器。
/// Windows 回环默认给 48 kHz 立体声 float32、10 ms 一包；旧手机每秒解析 100 包 5 KB JSON 会拖慢 UI。
/// 这里在电脑端把 48 kHz float32 立体声降成 24 kHz 16-bit PCM 立体声，并合并成 100 ms 一包
/// （约 1/4 流量、1/10 包数；手机端再配合抖动缓冲避免 Wi-Fi 小卡顿直接断音）。
/// 只有手机请求带 compact=1 时才启用，其他客户端保持原格式。
/// </summary>
internal sealed class ListenCompactor
{
    public const int OutRate = 24000;
    public const int OutChannels = 2;
    public const int OutBits = 16;
    private const int InRate = 48000;
    private const int FramesPerChunk = OutRate / 10; // 100 ms = 2400 frames
    private const int ChunkBytes = FramesPerChunk * OutChannels * 2;
    private readonly byte[] _out = new byte[ChunkBytes];
    private int _outPos;
    private float _carryL, _carryR;
    private bool _hasCarry;

    public IEnumerable<DeckAudioPacket> Push(DeckAudioPacket p)
    {
        if (p.Data is null)
        {
            // 静音保活包：只保留一个空包，让手机端知道流还活着
            yield return new DeckAudioPacket(OutRate, OutChannels, OutBits, "Pcm", null);
            yield break;
        }
        bool isFloat32 = p.Encoding == "IeeeFloat" && p.Bits == 32;
        bool isPcm = p.Encoding == "Pcm" && (p.Bits == 16 || p.Bits == 32);
        if (p.Rate != InRate || p.Channels != 2 || !(isFloat32 || isPcm))
        {
            // 非预期的采集格式：不转换，原样发出，手机端仍可处理
            yield return p;
            yield break;
        }
        var raw = Convert.FromBase64String(p.Data);
        int bytesPerSample = p.Bits / 8;
        int frames = raw.Length / bytesPerSample / 2;
        for (int f = 0; f < frames; f++)
        {
            int o = f * 2 * bytesPerSample;
            float l, r;
            if (isFloat32)
            {
                l = BitConverter.ToSingle(raw, o);
                r = BitConverter.ToSingle(raw, o + 4);
            }
            else if (p.Bits == 16)
            {
                l = BitConverter.ToInt16(raw, o) / 32768f;
                r = BitConverter.ToInt16(raw, o + 2) / 32768f;
            }
            else
            {
                l = BitConverter.ToInt32(raw, o) / 2147483648f;
                r = BitConverter.ToInt32(raw, o + 4) / 2147483648f;
            }
            if (!_hasCarry) { _carryL = l; _carryR = r; _hasCarry = true; continue; }
            // 48k→24k：相邻两帧求平均（简单抗混叠低通），每两帧输出一帧
            WriteFrame((_carryL + l) * 0.5f, (_carryR + r) * 0.5f);
            _hasCarry = false;
            if (_outPos >= ChunkBytes)
            {
                yield return new DeckAudioPacket(OutRate, OutChannels, OutBits, "Pcm", Convert.ToBase64String(_out, 0, ChunkBytes));
                _outPos = 0;
            }
        }
    }

    public IEnumerable<DeckAudioPacket> Flush()
    {
        _hasCarry = false;
        if (_outPos > 0)
        {
            int len = _outPos;
            _outPos = 0;
            yield return new DeckAudioPacket(OutRate, OutChannels, OutBits, "Pcm", Convert.ToBase64String(_out, 0, len));
        }
    }

    private void WriteFrame(float l, float r)
    {
        short sl = (short)Math.Clamp((int)MathF.Round(l * 32767f), -32768, 32767);
        short sr = (short)Math.Clamp((int)MathF.Round(r * 32767f), -32768, 32767);
        BinaryPrimitives.WriteInt16LittleEndian(_out.AsSpan(_outPos, 2), sl);
        BinaryPrimitives.WriteInt16LittleEndian(_out.AsSpan(_outPos + 2, 2), sr);
        _outPos += 4;
    }
}
