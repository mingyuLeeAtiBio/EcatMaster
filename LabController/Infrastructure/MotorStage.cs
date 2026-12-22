using System.Diagnostics;
using EcatMaster.Core.EtherCat;
using Pipette.Keyto.Models;

namespace LabController.Infrastructure;

/// <summary>시퀀스의 X · Y 스텝을 모터 축 1(상단) · 3(하단)으로 움직인다. 손으로 움직일 때와 같은 Z 인터록을 거친다.</summary>
/// <param name="getMaster">지금 연결된 마스터. 없으면 null</param>
/// <param name="interlock">SP13 Z 인터록</param>
/// <param name="refreshZ">SP13 의 상태를 새로 읽어 인터록에 넘긴다</param>
public sealed class MotorStage(Func<IEtherCatMaster?> getMaster, HeadInterlock interlock, Action refreshZ) : IKeytoSp13Stage
{
    public const int XAxisId = 1;
    public const int YAxisId = 3;

    /// <summary>이보다 목표에서 멀리 서면 도착하지 않은 것으로 본다.</summary>
    private const double ArrivalToleranceUm = 50;

    /// <summary>이보다 느리면 서 있는 것으로 본다(정지 중 속도 피드백의 잡음).</summary>
    public const int StandstillStepsPerSec = 100;

    /// <summary>바로 앞 스텝이 올린 Z 가 상태에 나타날 때까지 기다리는 한도.</summary>
    private const int InterlockWaitMs = 1500;

    /// <summary>명령이 축 상태에 나타날 때까지의 여유와, 선 뒤 위치가 가라앉기를 기다리는 한도.</summary>
    private const int CommandPickupMs = HeadInterlock.SettleMs + PollMs; // 이보다 일찍 끝내면 다음 스텝의 Z 하강을 인터록이 막는다
    private const int SettleMs = 500;

    private const int PollMs = 20;
    private const int TimeoutMarginMs = 10_000;

    private sealed record Job(string Name, Axis Axis, AxisCommand Command, int TargetSteps, double TimeoutMs);

    public static bool IsMoving(Axis axis) => axis.IsMotionActive || Math.Abs((long)axis.GetStatus().Velocity) > StandstillStepsPerSec;

    public string? GetProblem(bool usesX, bool usesY)
    {
        if (getMaster() is not { } master) return "모터가 연결되지 않았습니다. 모터 탭에서 먼저 연결하세요.";
        return (usesX ? Find(master, "X", XAxisId, out _) : null) ?? (usesY ? Find(master, "Y", YAxisId, out _) : null);
    }

    public string? ReadPosition(bool usesX, bool usesY, out double xUm, out double yUm)
    {
        xUm = yUm = 0;
        if (getMaster() is not { } master) return "모터가 연결되지 않았습니다. 모터 탭에서 먼저 연결하세요.";
        return (usesX ? Read(master, "X", XAxisId, out xUm) : null) ?? (usesY ? Read(master, "Y", YAxisId, out yUm) : null);
    }

    private static string? Read(IEtherCatMaster master, string name, int id, out double um)
    {
        um = 0;
        if (master.Axes.FirstOrDefault(a => a.Id == id) is not { } axis) return $"{name} 축({id}번)이 없습니다.";
        if (!axis.Online || !master.GetStatus().CycleAlive) return $"{name} 축({id}번)이 오프라인입니다.";
        if (IsMoving(axis)) return $"{name} 축이 움직이고 있습니다. 선 뒤에 다시 누르세요.";
        um = Math.Round(axis.Mechanics.StepsToUser(axis.GetStatus().Position, UserUnit.Um), 1);
        return null;
    }

    private static string? Find(IEtherCatMaster master, string name, int id, out Axis? axis)
    {
        axis = master.Axes.FirstOrDefault(a => a.Id == id);
        if (axis is null) return $"{name} 축({id}번)이 없습니다.";
        var status = axis.GetStatus();
        if (!status.Online) return $"{name} 축({id}번)이 오프라인입니다.";
        if (status.Fault) return $"{name} 축({id}번)에 알람이 있습니다(0x{status.ErrorCode:X4}).";
        return status.Enabled ? null : $"{name} 축({id}번)의 서보가 꺼져 있습니다.";
    }

    public bool Move(KeytoSp13StageMove? x, KeytoSp13StageMove? y, Func<bool> isCancelled, out string detail)
    {
        if (getMaster() is not { } master)
        {
            detail = "모터가 연결되지 않았습니다.";
            return false;
        }

        var jobs = new List<Job>();
        foreach (var (name, id, move) in new[] { ("X", XAxisId, x), ("Y", YAxisId, y) })
        {
            if (move is null) continue;
            if (Find(master, name, id, out var axis) is { } problem)
            {
                detail = problem;
                return false;
            }
            if (IsMoving(axis!))
            {
                detail = $"{name} 축이 이미 움직이고 있습니다.";
                return false;
            }
            jobs.Add(Plan(name, axis!, move));
        }

        if (!Start(jobs, isCancelled, out detail)) return false;

        bool ok = false;
        try
        {
            ok = WaitArrival(master, jobs, isCancelled, out detail);
            return ok;
        }
        finally
        {
            // 하나가 실패하면 함께 출발한 축도 세운다.
            if (!ok) foreach (var job in jobs) job.Axis.Submit(new AxisCommand(AxisCommandKind.Halt));
        }
    }

    private static Job Plan(string name, Axis axis, KeytoSp13StageMove move)
    {
        // 화면의 단위 선택(µm / step)과 관계없이 시퀀스는 늘 µm 다.
        var command = axis.MakeMove(move.Relative, move.Position, move.Velocity, move.Acceleration, move.Acceleration, UserUnit.Um);
        int from = axis.GetStatus().Position;
        int target = move.Relative ? from + command.Position : command.Position;
        double distanceUm = Math.Abs(axis.Mechanics.StepsToUser((double)target - from, UserUnit.Um));
        double seconds = distanceUm / move.Velocity + 2 * move.Velocity / move.Acceleration;
        return new Job(name, axis, command, target, seconds * 1000 + TimeoutMarginMs);
    }

    private bool Start(List<Job> jobs, Func<bool> isCancelled, out string detail)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (isCancelled())
            {
                detail = "정지";
                return false;
            }
            refreshZ();
            string? reason = interlock.TryStartAxis(() =>
            {
                foreach (var job in jobs) job.Axis.Submit(job.Command);
            });
            if (reason is null)
            {
                detail = "";
                return true;
            }
            if (clock.ElapsedMilliseconds > InterlockWaitMs)
            {
                detail = $"인터록이 막음: {reason}";
                return false;
            }
            Thread.Sleep(PollMs);
        }
    }

    private bool WaitArrival(IEtherCatMaster master, List<Job> jobs, Func<bool> isCancelled, out string detail)
    {
        var clock = Stopwatch.StartNew();
        var stoppedAt = new long?[jobs.Count];
        while (true)
        {
            Thread.Sleep(PollMs);
            if (isCancelled())
            {
                detail = "정지";
                return false;
            }
            if (!ReferenceEquals(getMaster(), master) || !master.GetStatus().CycleAlive)
            {
                detail = "모터 연결이 끊겼습니다.";
                return false;
            }

            bool all = true;
            for (int i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                if (Find(master, job.Name, job.Axis.Id, out _) is { } problem)
                {
                    detail = problem;
                    return false;
                }
                if (clock.ElapsedMilliseconds > job.TimeoutMs)
                {
                    detail = $"{job.Name} 축 이동 시간 초과({job.TimeoutMs / 1000:F0} s)";
                    return false;
                }
                if (clock.ElapsedMilliseconds < CommandPickupMs || IsMoving(job.Axis))
                {
                    stoppedAt[i] = null;
                    all = false;
                    continue;
                }

                double error = job.Axis.Mechanics.StepsToUser((double)job.Axis.GetStatus().Position - job.TargetSteps, UserUnit.Um);
                if (Math.Abs(error) <= ArrivalToleranceUm) continue;

                all = false;
                stoppedAt[i] ??= clock.ElapsedMilliseconds;
                if (clock.ElapsedMilliseconds - stoppedAt[i] < SettleMs) continue;
                string cause = job.Axis.LastError is { Length: > 0 } last ? $" ({last})" : "";
                detail = $"{job.Name} 축이 목표에서 {error:F0} µm 떨어진 곳에 섰습니다{cause}";
                return false;
            }

            if (!all) continue;
            detail = string.Join("  ", jobs.Select(j => $"{j.Name} {j.Axis.Mechanics.StepsToUser(j.Axis.GetStatus().Position, UserUnit.Um):F0} µm"));
            return true;
        }
    }
}
