using System.Diagnostics;
using System.Globalization;
using System.Text;
using Pipette.Keyto.Protocols;

namespace Pipette.Keyto.Transport;

/// <summary>
/// 가상 SP13 헤드(스프레더 + SP13 8대 + HSZ 축 8대). 포트 이름을 <see cref="PortName"/> 으로 고르면 쓰인다.
/// KT_OEM 프레임을 바이트 단위로 해석하므로 드라이버의 프레임 · CRC · 응답 해석까지 실제와 같은 길을 지난다.
/// 노드는 명령한 속도로 시간에 따라 움직이고, 초기화 전 동작 · 동작 중 재명령은 노드 오류가 된다.
/// 힘 · 압력 · 막힘 같은 물리 현상과 통신 지연은 흉내 내지 않는다. 화면과 순서를 확인하는 용도다.
/// </summary>
public sealed class SimulatedSpreaderPort : ISpreaderPort
{
    /// <summary>포트 목록에 나타나는 이름.</summary>
    public const string PortName = "SIM";

    /// <summary>가상 액면의 높이(µm). 감지 이동이 이 높이를 지나면 액면이 잡힌다.</summary>
    public const int LiquidSurfaceUm = 85000;

    /// <summary>팁 장착 명령이 내려가 멈추는 높이(µm).</summary>
    private const int TipRackUm = 60000;

    private const int Channels = 8;
    private const int ZStart = 41;
    private const int ZStrokeUm = 180000;
    private const int MaxPistonRaw = 110000;

    private const int StatusBusy = 1;
    private const int StatusBadParameter = 10;
    private const int StatusNodeBusy = 16;
    private const int StatusAdpNotInitialized = 17;
    private const int StatusLldFailed = 22;
    private const int StatusZNotInitialized = 18;

    /// <summary>모터 하나. 위치는 시작 · 목표 · 시간에서 그때그때 계산한다.</summary>
    private sealed class Motor
    {
        public bool Initialized;
        public int Alarm;
        public Action? OnDone;
        private double _from, _to;
        private long _startMs, _endMs;

        public bool IsBusy(long now) => now < _endMs;
        public double Target => _to;
        public long RemainingMs(long now) => Math.Max(_endMs - now, 0);

        public double Position(long now) =>
            now >= _endMs ? _to : _from + (_to - _from) * (now - _startMs) / (_endMs - _startMs);

        public void Move(long now, double target, double velocity, Action? onDone = null) =>
            Hold(now, target, (long)Math.Ceiling(Math.Abs(target - Position(now)) / Math.Max(velocity, 1) * 1000), onDone);

        /// <summary>정한 시간 동안 목표로 간다. 거리가 0 이어도 그 시간만큼 동작 중이다.</summary>
        public void Hold(long now, double target, long durationMs, Action? onDone = null)
        {
            _from = Position(now);
            _to = target;
            _startMs = now;
            _endMs = now + Math.Max(durationMs, 1);
            OnDone = onDone;
        }

        public void Halt(long now)
        {
            _from = _to = Position(now);
            _endMs = now;
            OnDone = null;
        }

        /// <summary>끝난 동작의 뒤처리를 한 번 부른다.</summary>
        public void Settle(long now)
        {
            if (IsBusy(now) || OnDone is not { } done) return;
            OnDone = null;
            done();
        }
    }

    private readonly Motor[] _adp = NewMotors(Channels);
    private readonly Motor[] _z = NewMotors(Channels);
    private readonly Motor _spreader = NewSpreader();
    private readonly bool[] _tip = new bool[Channels];
    private readonly bool[] _liquid = new bool[Channels];
    private readonly Dictionary<(int Node, int Index, int Sub), long> _objects = new();
    private readonly Dictionary<int, long> _system = new() { [50] = 38400, [51] = 38400 };

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<byte> _rx = new();
    private readonly Queue<byte> _tx = new();
    private readonly object _lock = new();

    public bool IsOpen { get; private set; }
    public int BytesToRead { get { lock (_lock) return _tx.Count; } }
    public void Open() => IsOpen = true;
    public void Close() => IsOpen = false;
    public void Dispose() => Close();

    private long Now => _clock.ElapsedMilliseconds;

    private static Motor[] NewMotors(int count) => Enumerable.Range(0, count).Select(_ => new Motor()).ToArray();

    private static Motor NewSpreader()
    {
        var motor = new Motor();
        motor.Hold(0, 9000, 1);
        return motor;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (_tx.Count == 0) throw new TimeoutException();
            int n = Math.Min(count, _tx.Count);
            for (int i = 0; i < n; i++) buffer[offset + i] = _tx.Dequeue();
            return n;
        }
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        if (!IsOpen) throw new InvalidOperationException("가상 포트가 닫혀 있습니다.");
        lock (_lock)
        {
            _rx.AddRange(buffer.AsSpan(offset, count).ToArray());
            while (TryTakeCommand(out char command, out string data))
                Handle(command, data);
        }
    }

    // ── 프레임 ──

    private bool TryTakeCommand(out char command, out string data)
    {
        command = default;
        data = string.Empty;
        while (_rx.Count > 0 && _rx[0] != KeytoSpreaderProtocol.CommandHeader) _rx.RemoveAt(0);
        if (_rx.Count < 6) return false;

        int length = (_rx[2] << 8) | _rx[3];
        if (_rx.Count < 6 + length) return false;

        byte[] frame = _rx.Take(6 + length).ToArray();
        _rx.RemoveRange(0, frame.Length);
        if (KeytoSpreaderProtocol.CalculateCrc16(frame.AsSpan(0, frame.Length - 2)) != ((frame[^2] << 8) | frame[^1]))
            return false; // 실제 장치처럼 답하지 않는다

        command = (char)frame[1];
        data = Encoding.ASCII.GetString(frame, 4, length);
        return true;
    }

    private void Reply(char command, int status, string data = "")
    {
        byte[] payload = Encoding.ASCII.GetBytes(data);
        byte[] frame = new byte[5 + payload.Length + 2];
        frame[0] = KeytoSpreaderProtocol.ResponseHeader;
        frame[1] = (byte)command;
        frame[2] = (byte)status;
        frame[3] = (byte)(payload.Length >> 8);
        frame[4] = (byte)payload.Length;
        payload.CopyTo(frame, 5);
        ushort crc = KeytoSpreaderProtocol.CalculateCrc16(frame.AsSpan(0, frame.Length - 2));
        frame[^2] = (byte)(crc >> 8);
        frame[^1] = (byte)crc;
        foreach (byte b in frame) _tx.Enqueue(b);
    }

    // ── 명령 ──

    private void Handle(char command, string data)
    {
        long now = Now;
        foreach (Motor motor in _adp.Concat(_z).Append(_spreader)) motor.Settle(now);

        try
        {
            switch (command)
            {
                case 'T':
                case 's':
                    Reply(command, 0);
                    break;
                case 'n':
                    Reply(command, 0, "0,SIM-SPREADER|" + string.Join("|",
                        Enumerable.Range(1, Channels).Select(a => $"{a},SIM-SP13").Concat(
                        Enumerable.Range(ZStart, Channels).Select(a => $"{a},SIM-HSZ"))));
                    break;
                case 'R':
                    Reply(command, 0, _system.GetValueOrDefault(Int(data)).ToString(CultureInfo.InvariantCulture));
                    break;
                case 'W':
                    string[] pair = data.Split(':');
                    _system[Int(pair[0])] = long.Parse(pair[1], CultureInfo.InvariantCulture);
                    Reply(command, 0);
                    break;
                case 'r':
                    Reply(command, 0, string.Join("|", data.Split(',').Select(range =>
                        string.Join(",", Expand(range).Select(a => NodeData(a, now))))));
                    break;
                case 'c':
                    string[] request = data.Split(':');
                    var objects = request[1].Split(',').Select(o => o.Split('.')).Select(o => (Index: Hex(o[0]), Sub: Int(o[1]))).ToArray();
                    Reply(command, 0, string.Join("|", Expand(request[0]).Select(node =>
                        $"{node},{string.Join(",", objects.Select(o => ReadObject(node, o.Index, o.Sub, now)))}")));
                    break;
                case 'E':
                    // 문법을 먼저 모두 해석해, 틀린 스크립트는 아무것도 움직이지 않고 거절한다.
                    var steps = data.Split('|').Select(ParseStep).ToArray();
                    Reply(command, 1);
                    foreach (var (nodes, name, args) in steps)
                        foreach (int node in nodes)
                            Execute(node, name, args, now);
                    break;
                default:
                    Reply(command, 12);
                    break;
            }
        }
        catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException)
        {
            Reply(command, 21, data);
        }
    }

    private static readonly HashSet<string> Commands =
        ["Zt", "Zz", "Zp", "Zd", "Zu", "Zg", "Sz", "Sp", "Ai", "Ae", "Az", "Ac", "Aw", "D"];

    private static (int[] Nodes, string Name, string[] Args) ParseStep(string step)
    {
        int split = 0;
        while (split < step.Length && (char.IsDigit(step[split]) || step[split] is ',' or '-' or '*')) split++;
        int[] nodes = Expand(step[..split].TrimEnd('*'));
        int length = split < step.Length && step[split] == 'D' ? 1 : 2;
        string name = step.Substring(split, Math.Min(length, step.Length - split));
        if (!Commands.Contains(name)) throw new FormatException(step);

        string[] args = step[(split + length)..].Split(',', StringSplitOptions.RemoveEmptyEntries);
        int required = name switch { "Zt" or "Ac" => 0, "Zz" or "Sz" => 1, "Zp" or "Zd" or "Zu" or "Zg" or "Sp" or "Aw" or "Ai" => 2, _ => 3 };
        if (args.Length < required) throw new FormatException(step);

        // 첫 인자만 16진수인 D 를 빼면 모두 정수여야 한다.
        for (int i = name == "D" ? 1 : 0; i < args.Length; i++) _ = long.Parse(args[i], CultureInfo.InvariantCulture);
        if (name == "D") _ = Hex(args[0]);
        return (nodes, name, args);
    }

    private void Execute(int node, string name, string[] args, long now)
    {
        if (name == "D")
        {
            WriteObject(node, Hex(args[0]), Int(args[1]), long.Parse(args[2], CultureInfo.InvariantCulture), now);
            return;
        }

        if (node == 0)
        {
            if (name == "Sz") { _spreader.Alarm = 0; _spreader.Initialized = true; _spreader.Move(now, 9000, Int(args[0])); }
            else if (name == "Sp" && Ready(_spreader, node, StatusAdpNotInitialized, now)) _spreader.Move(now, Int(args[0]), Int(args[1]));
            return;
        }

        if (node is >= 1 and <= Channels)
        {
            ExecuteAdp(node - 1, name, args, now);
            return;
        }

        int channel = node - ZStart;
        if (channel is < 0 or >= Channels) return;

        Motor axis = _z[channel];
        switch (name)
        {
            case "Zt":
                axis.Halt(now);
                return;
            case "Zz":
                axis.Alarm = 0;
                axis.Initialized = true;
                axis.Move(now, 0, Int(args[0]));
                return;
        }
        if (!Ready(axis, node, StatusZNotInitialized, now)) return;

        double position = axis.Position(now);
        double target = name switch
        {
            "Zp" => Int(args[0]),
            "Zd" => position + Int(args[0]),
            "Zu" => position - Int(args[0]),
            _ => Math.Max(position, TipRackUm), // Zg
        };
        if (target is < 0 or > ZStrokeUm)
        {
            Raise(axis, node, StatusBadParameter);
            return;
        }

        if (target < LiquidSurfaceUm) _liquid[channel] = false;
        axis.Move(now, target, Int(name == "Zg" ? args[0] : args[1]), name == "Zg" ? () => _tip[channel] = true : null);
    }

    private void ExecuteAdp(int channel, string name, string[] args, long now)
    {
        Motor adp = _adp[channel];
        int node = channel + 1;
        switch (name)
        {
            case "Aw":
                WriteObject(node, 0x2000, Int(args[0]), Int(args[1]), now);
                return;
            case "Az":
                bool eject = Int(args[2]) != 2;
                adp.Alarm = 0;
                adp.Initialized = true;
                adp.Move(now, 0, Int(args[0]) * 100.0, eject ? () => { _tip[channel] = false; _liquid[channel] = false; } : null);
                return;
            case "Ac":
                return;
        }
        if (!Ready(adp, node, StatusAdpNotInitialized, now)) return;

        double held = adp.Position(now);
        double target = name == "Ai" ? held + Int(args[0]) : held - Int(args[0]) + Int(args[1]);
        double velocity = Int(name == "Ai" ? args[1] : args[2]) * 100.0;
        if (target < 0 || target > MaxPistonRaw) Raise(adp, node, StatusBadParameter);
        else adp.Move(now, target, velocity);
    }

    private bool Ready(Motor motor, int node, int notInitialized, long now)
    {
        if (motor.IsBusy(now))
        {
            // 실제 장치와 같이 동작은 이어지고, 거부당했다는 보고만 올라온다.
            Report(node, StatusNodeBusy);
            return false;
        }
        if (!motor.Initialized)
        {
            Raise(motor, node, notInitialized);
            return false;
        }
        motor.Alarm = 0;
        return true;
    }

    private void Raise(Motor motor, int node, int status)
    {
        motor.Alarm = status;
        Report(node, status);
    }

    private void Report(int node, int status) => Reply('w', 23, $"0,{node},{status}");

    // ── 레지스터 ──

    private Motor? MotorOf(int node) =>
        node == 0 ? _spreader
        : node is >= 1 and <= Channels ? _adp[node - 1]
        : node is >= ZStart and < ZStart + Channels ? _z[node - ZStart]
        : null;

    private static int Status(Motor motor, long now) => motor.IsBusy(now) ? StatusBusy : motor.Alarm;

    private long NodeData(int address, long now) => address switch
    {
        17 => Status(_spreader, now),
        >= 40 and < 48 => _liquid[address - 40] ? 1 : 0,
        >= 48 and < 56 => _tip[address - 48] ? 1 : 0,
        >= 56 and < 64 => _liquid[address - 56] ? 2300 : 2000,
        >= 64 and < 72 => Round(_z[address - 64].Position(now)),
        72 => Round(_spreader.Position(now)),
        _ => 0,
    };

    private long ReadObject(int node, int index, int sub, long now)
    {
        bool isAdp = node is >= 1 and <= Channels, isAxis = node >= ZStart;
        return MotorOf(node) is not { } motor ? 0 : (index, sub) switch
        {
            (0x2000, 1) when !isAxis => Status(motor, now),
            (0x2000, 2) when isAdp => _liquid[node - 1] ? 1 : 0,
            (0x2000, 19) when isAdp => Round(motor.Position(now)),
            (0x2000, 100) when isAxis => Status(motor, now),
            (0x2000, 101) when isAxis => Round(motor.Position(now)),
            (0x4220, 0) when node == 0 => Round(motor.Position(now)),
            _ => _objects.GetValueOrDefault((node, index, sub)),
        };
    }

    private void WriteObject(int node, int index, int sub, long value, long now)
    {
        if (MotorOf(node) is not { } motor) return;
        bool isAdp = node is >= 1 and <= Channels, isAxis = node >= ZStart;

        if ((index, sub) == (0x9F00, 1)) motor.Halt(now);
        else if ((index, sub) == (0x9F00, 3) && value == 123456) { motor.Halt(now); motor.Alarm = 0; motor.Initialized = false; }
        else if (index == 0x2000 && ((sub == 1 && !isAxis) || (sub == 100 && isAxis))) motor.Alarm = (int)value;
        else if (isAdp && sub == 0 && index is (0x4032 or 0x4033)) StartLld(node - 1, (int)value, now);
        else _objects[(node, index, sub)] = value;
    }

    /// <summary>액면 감지. 진행 중인 Z 이동이 가상 액면을 지나면 그 높이에서 세우고, 아니면 제한 시간 뒤 상태 22 를 낸다.</summary>
    private void StartLld(int channel, int timeoutMs, long now)
    {
        Motor adp = _adp[channel], axis = _z[channel];
        if (!Ready(adp, channel + 1, StatusAdpNotInitialized, now)) return;

        double piston = adp.Position(now), z = axis.Position(now), target = axis.Target;
        _liquid[channel] = false;
        if (axis.IsBusy(now) && z <= LiquidSurfaceUm && target >= LiquidSurfaceUm)
        {
            long remaining = axis.RemainingMs(now);
            long hit = (long)(remaining * (LiquidSurfaceUm - z) / Math.Max(target - z, 1));
            if (hit <= timeoutMs)
            {
                axis.Hold(now, LiquidSurfaceUm, hit, () => _liquid[channel] = true);
                adp.Hold(now, piston, hit);
                return;
            }
        }
        adp.Hold(now, piston, timeoutMs, () => Raise(adp, channel + 1, StatusLldFailed));
    }

    // ── 해석 ──

    private static long Round(double value) => (long)Math.Round(value);
    private static int Int(string text) => int.Parse(text, CultureInfo.InvariantCulture);
    private static int Hex(string text) => int.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>"1-4,7" → 1,2,3,4,7</summary>
    private static int[] Expand(string addresses) => addresses.Split(',').SelectMany(part =>
    {
        string[] ends = part.Split('-');
        int first = Int(ends[0]), last = Int(ends[^1]);
        if (last < first || last - first > 255) throw new FormatException(part);
        return Enumerable.Range(first, last - first + 1);
    }).ToArray();
}
