using System.Text;

namespace Pipette.Keyto.Protocols;

/// <summary>스프레더(MADP 중앙 노드) 응답 프레임(0x55 헤더).</summary>
/// <param name="Command">보낸 명령 문자와 같다. 'w' 는 장치가 스스로 올리는 알람이다.</param>
/// <param name="Status">시스템 상태(스프레더 매뉴얼 12.1).</param>
/// <param name="Data">ASCII 데이터 영역. 없으면 빈 문자열.</param>
public sealed record KeytoSpreaderResponseFrame(char Command, byte Status, string Data);

/// <summary>
/// Keyto ADP 스프레더의 KT_OEM 프로토콜(스프레더 매뉴얼 G-SADP-008 7.2) 프레임 조립·분해.
/// 명령: [0xAA][Command][Length 2][Data...][CRC16 2]
/// 응답: [0x55][Command][Status][Length 2][Data...][CRC16 2]
/// Length 와 CRC16 은 상위 바이트가 먼저 온다. CRC16 은 Modbus 다항식(0xA001, 초기값 0xFFFF)으로
/// 헤더부터 데이터 마지막 바이트까지 계산한다.
/// 단채널 ADP·HSZ 축에 직접 붙는 KT_OEM(<see cref="KeytoOemProtocol"/>)과는 프레임이 다르다.
/// </summary>
public static class KeytoSpreaderProtocol
{
    public const byte CommandHeader = 0xAA;
    public const byte ResponseHeader = 0x55;

    /// <summary>데이터 영역 최대 길이(매뉴얼 7.2).</summary>
    public const int MaxDataLength = 1000;

    private const int ResponseHeaderLength = 5; // 헤더 ~ Length
    private const int CrcLength = 2;

    public static byte[] BuildCommand(char command, string data)
    {
        byte[] payload = Encoding.ASCII.GetBytes(data ?? string.Empty);
        if (payload.Length > MaxDataLength)
            throw new ArgumentException($"데이터 영역은 {MaxDataLength} 바이트 이하여야 합니다.", nameof(data));

        byte[] frame = new byte[4 + payload.Length + CrcLength];
        frame[0] = CommandHeader;
        frame[1] = (byte)command;
        frame[2] = (byte)(payload.Length >> 8);
        frame[3] = (byte)(payload.Length & 0xFF);
        payload.CopyTo(frame, 4);

        ushort crc = CalculateCrc16(frame.AsSpan(0, frame.Length - CrcLength));
        frame[^2] = (byte)(crc >> 8);
        frame[^1] = (byte)(crc & 0xFF);
        return frame;
    }

    /// <summary>
    /// 수신 버퍼 앞쪽에서 응답 프레임 1개를 꺼낸다.
    /// 0x55 앞의 바이트와 CRC 가 맞지 않는 프레임은 버려 다음 헤더부터 다시 맞춘다.
    /// </summary>
    public static KeytoFrameExtractStatus TryExtractOneFrame(
        List<byte> buffer,
        out KeytoSpreaderResponseFrame? frame)
    {
        frame = null;

        int headerIndex = buffer.IndexOf(ResponseHeader);
        if (headerIndex < 0)
        {
            bool hadNoise = buffer.Count > 0;
            buffer.Clear();
            return hadNoise
                ? KeytoFrameExtractStatus.InvalidFrameRemoved
                : KeytoFrameExtractStatus.NeedMoreData;
        }
        if (headerIndex > 0)
        {
            buffer.RemoveRange(0, headerIndex);
            return KeytoFrameExtractStatus.InvalidFrameRemoved;
        }

        if (buffer.Count < ResponseHeaderLength + CrcLength)
            return KeytoFrameExtractStatus.NeedMoreData;

        int dataLength = (buffer[3] << 8) | buffer[4];
        if (dataLength > MaxDataLength)
        {
            // 길이가 규격 밖이면 헤더가 아니라 데이터 속 0x55 다.
            buffer.RemoveAt(0);
            return KeytoFrameExtractStatus.InvalidFrameRemoved;
        }

        int totalLength = ResponseHeaderLength + dataLength + CrcLength;
        if (buffer.Count < totalLength)
            return KeytoFrameExtractStatus.NeedMoreData;

        byte[] raw = new byte[totalLength];
        buffer.CopyTo(0, raw, 0, totalLength);
        ushort expected = (ushort)((raw[^2] << 8) | raw[^1]);
        if (CalculateCrc16(raw.AsSpan(0, totalLength - CrcLength)) != expected)
        {
            buffer.RemoveAt(0);
            return KeytoFrameExtractStatus.InvalidFrameRemoved;
        }

        buffer.RemoveRange(0, totalLength);
        frame = new KeytoSpreaderResponseFrame(
            (char)raw[1],
            raw[2],
            Encoding.ASCII.GetString(raw, ResponseHeaderLength, dataLength));
        return KeytoFrameExtractStatus.FrameExtracted;
    }

    public static ushort CalculateCrc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xFFFF;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }
        return crc;
    }
}
