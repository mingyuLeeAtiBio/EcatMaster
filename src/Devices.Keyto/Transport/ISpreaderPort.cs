using System.IO.Ports;

namespace Pipette.Keyto.Transport;

/// <summary>스프레더와 바이트를 주고받는 통로. 실제 직렬 포트와 가상 장치가 같은 드라이버 코드를 쓰게 한다.</summary>
public interface ISpreaderPort : IDisposable
{
    bool IsOpen { get; }
    int BytesToRead { get; }
    void Open();
    void Close();

    /// <exception cref="TimeoutException">제한 시간 안에 온 바이트가 없다.</exception>
    int Read(byte[] buffer, int offset, int count);
    void Write(byte[] buffer, int offset, int count);
}

/// <summary>실제 직렬 포트(8N1). RS232 · RS485(자동 방향 전환 컨버터) 모두 PC 에서는 COM 포트로 보인다.</summary>
public sealed class SerialSpreaderPort : ISpreaderPort
{
    private readonly SerialPort _port;

    public SerialSpreaderPort(string name, int baudRate, int readTimeoutMs, int writeTimeoutMs) =>
        _port = new SerialPort(name, baudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = readTimeoutMs,
            WriteTimeout = writeTimeoutMs,
        };

    public bool IsOpen => _port.IsOpen;
    public int BytesToRead => _port.BytesToRead;
    public void Open() => _port.Open();
    public void Close() => _port.Close();
    public int Read(byte[] buffer, int offset, int count) => _port.Read(buffer, offset, count);
    public void Write(byte[] buffer, int offset, int count) => _port.Write(buffer, offset, count);
    public void Dispose() => _port.Dispose();
}
