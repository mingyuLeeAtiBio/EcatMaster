using static Pipette.Core.Models.IPipette;
using Keys = Pipette.Keyto.Models.KeytoSp13StepCatalog;

namespace Pipette.Keyto.Models;

/// <summary>실행 중 스텝 하나의 상태.</summary>
public enum KeytoSp13StepState
{
    Pending,
    Running,
    Done,
    Failed,
}

/// <summary>
/// <see cref="KeytoSp13Sequence"/> 를 헤드에 실행한다. 스텝마다 명령을 보내고 완료를 기다린 뒤 다음으로 간다.
/// 스텝이 실패하거나 취소되면 그 자리에서 끝난다. 부르는 쪽이 작업 스레드에서 부른다.
/// </summary>
public sealed class KeytoSp13SequenceRunner
{
    /// <summary>동작 한 번의 완료 대기 한도.</summary>
    public const int MotionTimeoutMs = 30000;

    private const double ZStrokeMm = 180;

    private const string LogPublisher = "SP13 액면 감지";

    /// <summary>간격이 목표에 왔다고 보는 허용 오차(µm).</summary>
    private const int SpacingToleranceUm = 100;

    private readonly IKeytoSp13MultiChannelPipette _pipette;

    /// <summary>사용자 확인 스텝이 부른다. false 를 돌리면 시퀀스를 끝낸다. 없으면 확인 스텝은 그냥 지나간다.</summary>
    public Func<string, bool>? ConfirmHandler { get; set; }

    /// <summary>액면 감지 스텝이 채널별 결과(Z 위치 · 압력)를 남길 로거. 없으면 남기지 않는다.</summary>
    public BioCore.Services.ILoggerService? Logger { get; set; }

    /// <summary>X · Y 이동 스텝이 쓸 축. 없으면 그 스텝은 실패한다.</summary>
    public IKeytoSp13Stage? Stage { get; set; }

    public KeytoSp13SequenceRunner(IKeytoSp13MultiChannelPipette pipette)
    {
        _pipette = pipette ?? throw new ArgumentNullException(nameof(pipette));
    }

    private static int ToUm(double mm) => (int)Math.Round(mm * 1000);

    /// <summary>
    /// <paramref name="startIndex"/> 번째 스텝부터 끝까지 돈다. 처음부터 돌 때만 시퀀스 반복 횟수를 따른다.
    /// 반복 구간 안에서 시작하면 그 구간은 남은 스텝만 한 번 돈다.
    /// </summary>
    /// <param name="report">스텝 상태가 바뀔 때 (스텝 번호(0부터), 상태, 설명)</param>
    /// <param name="message">끝난 이유</param>
    public bool Run(KeytoSp13Sequence sequence, int startIndex, CancellationToken cancel,
        Action<int, KeytoSp13StepState, string?> report, out string message)
    {
        int laps = startIndex == 0 ? Math.Max(sequence.Repeat, 1) : 1;
        for (int lap = 0; lap < laps; lap++)
        {
            if (lap > 0)
            {
                for (int i = 0; i < sequence.Steps.Count; i++)
                    report(i, KeytoSp13StepState.Pending, null);
            }

            if (!RunOnce(sequence, lap == 0 ? startIndex : 0, cancel, report, out message))
                return false;
        }

        message = laps > 1 ? $"시퀀스 완료 ({laps}회)" : "시퀀스 완료";
        return true;
    }

    private bool RunOnce(KeytoSp13Sequence sequence, int startIndex, CancellationToken cancel,
        Action<int, KeytoSp13StepState, string?> report, out string message)
    {
        // 반복 시작마다 (시작 스텝 번호, 남은 횟수).
        var loops = new Stack<(int Start, int Remaining)>();
        int index = startIndex;
        while (index < sequence.Steps.Count)
        {
            if (cancel.IsCancellationRequested)
            {
                message = $"{index + 1}번 스텝 앞에서 정지";
                return false;
            }

            KeytoSp13SequenceStep step = sequence.Steps[index];
            switch (step.Type)
            {
                case KeytoSp13StepType.RepeatStart:
                    loops.Push((index, Math.Max((int)step.Get(Keys.Count), 1)));
                    report(index, KeytoSp13StepState.Done, $"남은 횟수 {loops.Peek().Remaining}");
                    index++;
                    continue;

                case KeytoSp13StepType.RepeatEnd:
                    if (loops.Count > 0)
                    {
                        (int start, int remaining) = loops.Pop();
                        if (remaining > 1)
                        {
                            loops.Push((start, remaining - 1));
                            report(start, KeytoSp13StepState.Done, $"남은 횟수 {remaining - 1}");
                            for (int i = start + 1; i <= index; i++)
                                report(i, KeytoSp13StepState.Pending, null);
                            index = start + 1;
                            continue;
                        }
                    }
                    report(index, KeytoSp13StepState.Done, null);
                    index++;
                    continue;
            }

            report(index, KeytoSp13StepState.Running, null);
            bool ok = ExecuteStep(step, cancel, out string detail);
            report(index, ok ? KeytoSp13StepState.Done : KeytoSp13StepState.Failed, detail);
            if (!ok)
            {
                message = $"{index + 1}번 {KeytoSp13StepCatalog.Get(step.Type).Name} 실패" + (detail.Length > 0 ? $": {detail}" : " — 로그를 확인하세요");
                return false;
            }
            index++;
        }

        message = "시퀀스 완료";
        return true;
    }

    /// <summary>동작 스텝 하나를 실행하고 끝날 때까지 기다린다. 반복 시작 · 끝은 <see cref="Run"/> 이 다루므로 여기서는 아무 일도 하지 않는다.</summary>
    /// <param name="detail">스텝 줄에 보일 결과(액면 감지 결과 등). 없으면 빈 글</param>
    public bool ExecuteStep(KeytoSp13SequenceStep step, CancellationToken cancel, out string detail)
    {
        detail = string.Empty;
        bool[] all = Enumerable.Repeat(true, _pipette.TipCount).ToArray();
        bool[] tips = all;
        if (KeytoSp13StepCatalog.Get(step.Type).UsesChannels)
        {
            bool[]? parsed = KeytoSp13SequenceStep.ParseChannels(step.Channels, _pipette.TipCount);
            if (parsed == null)
            {
                detail = $"채널 '{step.Channels}' 을(를) 읽을 수 없습니다.";
                return false;
            }
            tips = parsed;
        }

        double P(string key) => step.Get(key);
        int I(string key) => (int)Math.Round(step.Get(key));
        const int t = MotionTimeoutMs;

        switch (step.Type)
        {
            case KeytoSp13StepType.InitializeAll:
                return _pipette.InitializeZAxis() && _pipette.WaitZAxisDone(all, t) &&
                       _pipette.InitializeSpace() && _pipette.WaitSpaceDone(t) &&
                       _pipette.InitializeADP() && _pipette.WaitADPDone(all, t);
            case KeytoSp13StepType.InitializeZ:
                return _pipette.InitializeZAxis() && _pipette.WaitZAxisDone(all, t);
            case KeytoSp13StepType.InitializeSpreader:
                return _pipette.InitializeSpace() && _pipette.WaitSpaceDone(t);
            case KeytoSp13StepType.InitializeAdp:
                return _pipette.InitializeADP() && _pipette.WaitADPDone(all, t);

            case KeytoSp13StepType.MoveZ:
                return _pipette.MoveZPosition(tips, I(Keys.PositionUm), I(Keys.VelocityUmS)) && _pipette.WaitZAxisDone(tips, t);
            case KeytoSp13StepType.MoveZUp:
                return _pipette.MoveZUp(tips, I(Keys.DistanceUm), I(Keys.VelocityUmS), 0) && _pipette.WaitZAxisDone(tips, t);
            case KeytoSp13StepType.MoveZDown:
                return _pipette.MoveZDown(tips, I(Keys.DistanceUm), I(Keys.VelocityUmS), ToUm(ZStrokeMm)) && _pipette.WaitZAxisDone(tips, t);
            case KeytoSp13StepType.SetSpacing:
                return _pipette.SetPipetteSpacing(I(Keys.SpacingUm), I(Keys.VelocityUmS)) && _pipette.WaitSpaceDone(t);

            case KeytoSp13StepType.MoveZAndSpacing:
            {
                if (!_pipette.MoveZAndSpacing(tips, I(Keys.PositionUm), I(Keys.VelocityUmS), I(Keys.SpacingUm), I(Keys.SpacingUmS)) ||
                    !_pipette.WaitZAxisDone(tips, t) || !_pipette.WaitSpaceDone(t))
                    return false;

                // 스프레더가 간격 명령을 받지 않아도 노드 상태는 대기로 남으므로, 간격이 목표에 왔는지 읽어서 확인한다.
                if (!_pipette.UpdateProperty(PipetteProperty.Spacing))
                {
                    detail = "간격을 읽지 못했습니다.";
                    return false;
                }
                int spacing = _pipette.CurrentSpacing, target = I(Keys.SpacingUm);
                if (Math.Abs(spacing - target) > SpacingToleranceUm)
                {
                    detail = $"간격이 움직이지 않았습니다(목표 {target} µm, 지금 {spacing} µm). 스프레더가 Z 축과 함께 보낸 간격 명령을 실행하지 않았습니다.";
                    return false;
                }
                return true;
            }

            case KeytoSp13StepType.MoveStageX:
            case KeytoSp13StepType.MoveStageY:
            case KeytoSp13StepType.MoveStageXY:
            {
                if (Stage == null)
                {
                    detail = "X · Y 축이 없는 프로그램입니다.";
                    return false;
                }
                KeytoSp13StageMove Axis(string position, string velocity) =>
                    new(P(position), P(velocity), P(Keys.AccelerationUmS2), P(Keys.Relative) != 0);
                return Stage.Move(
                    step.Type == KeytoSp13StepType.MoveStageY ? null : Axis(Keys.XUm, Keys.XUmS),
                    step.Type == KeytoSp13StepType.MoveStageX ? null : Axis(Keys.YUm, Keys.YUmS),
                    () => cancel.IsCancellationRequested || _pipette.IsStopped, out detail);
            }

            case KeytoSp13StepType.PickupTip:
                return _pipette.PickupTip(tips, I(Keys.VelocityUmS), ToUm(ZStrokeMm), I(Keys.Percent)) && _pipette.WaitZAxisDone(tips, t);
            case KeytoSp13StepType.EjectTip:
                return _pipette.EjectTip(tips, I(Keys.VelocityUlS)) && _pipette.WaitADPDone(tips, t);

            case KeytoSp13StepType.Aspirate:
                return _pipette.Aspirate(tips, I(Keys.VolumeUl), I(Keys.VelocityUlS), I(Keys.CutoffUlS)) && _pipette.WaitADPDone(tips, t);
            case KeytoSp13StepType.Dispense:
                return _pipette.Dispense(tips, I(Keys.VolumeUl), I(Keys.VelocityUlS), I(Keys.CutoffUlS), I(Keys.ReAspirateRaw)) && _pipette.WaitADPDone(tips, t);
            case KeytoSp13StepType.AspirateEx:
                return AspirateEx(_pipette, tips, P(Keys.VolumeUl), I(Keys.VelocityUlS), Options(step), UseZ(step), I(Keys.ZUm), I(Keys.VelocityUmS), I(Keys.SettleMs), out detail);
            case KeytoSp13StepType.DispenseEx:
                return DispenseEx(_pipette, tips, P(Keys.VolumeUl), I(Keys.VelocityUlS), Options(step), UseZ(step), I(Keys.ZUm), I(Keys.VelocityUmS), out detail);
            case KeytoSp13StepType.WasteLiquid:
                return _pipette.WasteLiquid(tips, I(Keys.VelocityUlS), I(Keys.CutoffUlS)) && _pipette.WaitADPDone(tips, t);
            case KeytoSp13StepType.Mix:
                for (int i = 0; i < I(Keys.Cycles); i++)
                {
                    if (cancel.IsCancellationRequested)
                        return false;
                    if (!_pipette.Aspirate(tips, I(Keys.VolumeUl), I(Keys.VelocityUlS), I(Keys.CutoffUlS)) || !_pipette.WaitADPDone(tips, t) ||
                        !_pipette.Dispense(tips, I(Keys.VolumeUl), I(Keys.DispenseUlS), I(Keys.CutoffUlS)) || !_pipette.WaitADPDone(tips, t))
                        return false;
                }
                return true;

            case KeytoSp13StepType.DetectLiquid:
                return DetectLiquidLevel(_pipette, tips, I(Keys.TargetZUm), I(Keys.ApproachUmS), I(Keys.DetectUmS), I(Keys.DepthUm),
                    P(Keys.PreAspirateAir) != 0, out detail, Logger);
            case KeytoSp13StepType.DetectAndAspirate:
                return DetectAndAspirate(_pipette, tips, I(Keys.TargetZUm), I(Keys.ApproachUmS), I(Keys.DetectUmS), I(Keys.DepthUm),
                    P(Keys.PreAspirateAir) != 0, I(Keys.FollowUm), I(Keys.VolumeUl), I(Keys.VelocityUlS), out detail, Logger);

            case KeytoSp13StepType.Wait:
                // 정지에 바로 반응하도록 잘게 나눠 잔다.
                for (int left = I(Keys.Ms); left > 0; left -= 50)
                {
                    if (cancel.IsCancellationRequested || _pipette.IsStopped)
                        return false;
                    Thread.Sleep(Math.Min(left, 50));
                }
                return true;

            case KeytoSp13StepType.Confirm:
                if (ConfirmHandler == null || ConfirmHandler(string.IsNullOrWhiteSpace(step.Text) ? "계속할까요?" : step.Text))
                    return true;
                detail = "사용자가 계속하지 않음";
                return false;

            case KeytoSp13StepType.RawScript:
                // 스크립트가 어느 노드를 움직이는지 알 수 없어 세 장치가 모두 설 때까지 기다린다.
                return _pipette.RunRawScript(step.Text ?? string.Empty) &&
                       _pipette.WaitZAxisDone(all, t) && _pipette.WaitADPDone(all, t) && _pipette.WaitSpaceDone(t);

            default:
                return true;
        }
    }

    private static KeytoSp13LiquidOptions Options(KeytoSp13SequenceStep step) =>
        new(step.Get(Keys.UseCalibration) != 0, step.Get(Keys.UseLeadingAir) != 0, step.Get(Keys.UseTrailingAir) != 0);

    /// <summary>EX 스텝이 Z 를 움직이는가. "Z 이동 사용" 값이 없는 파일은 Z 값이 0 보다 크면 움직이는 것으로 읽는다.</summary>
    private static bool UseZ(KeytoSp13SequenceStep step) =>
        step.Params.ContainsKey(Keys.UseZ) ? step.Get(Keys.UseZ) != 0 : step.Get(Keys.ZUm) > 0;

    private static int ToRaw(double ul) => (int)Math.Round(ul * 100);

    /// <summary>Z 를 <paramref name="zUm"/> 로 보낸다. 돌아올 높이(고른 채널 중 가장 높은 곳, µm)를 <paramref name="returnUm"/> 에 준다.</summary>
    private static bool MoveToWorkZ(IKeytoSp13MultiChannelPipette pipette, bool[] tips, int zUm, int zUmS, out int returnUm)
    {
        returnUm = 0;
        if (!pipette.UpdateProperty(PipetteProperty.PositionZ))
            return false;

        returnUm = pipette.CurrentPositionZ.Where((_, i) => i < tips.Length && tips[i]).DefaultIfEmpty(0).Min();
        return pipette.MoveZPosition(tips, zUm, zUmS) && pipette.WaitZAxisDone(tips, MotionTimeoutMs);
    }

    /// <summary>
    /// 팁 프로파일을 쓰는 흡인. 순서: 선흡인 공기 → (Z 하강) → 액체 흡인 → 안정 대기 → (Z 원래 높이) → 후행 공기.
    /// 액체량은 보정을 켜면 프로파일의 보정 포인트로 바꾼 값을 보낸다. 세 양의 합에 지금 피스톤 위치를 더한 값이
    /// 프로파일의 피스톤 한도를 넘으면 아무것도 하지 않고 끝낸다.
    /// <paramref name="useZ"/> 가 꺼져 있으면 Z 를 움직이지 않으므로, 공기를 뽑는 순간 팁이 액체 밖에 있게 하는 것은 부르는 쪽 몫이다.
    /// </summary>
    /// <param name="volumeUl">실제로 옮기려는 액체량(µL). 팁 공칭 용량까지</param>
    /// <param name="useZ">Z 를 움직인다. 꺼져 있으면 지금 높이에서 흡인한다</param>
    /// <param name="zUm">액체를 흡인할 Z 위치(µm). <paramref name="useZ"/> 가 켜져 있을 때만 쓴다</param>
    /// <param name="settleMs">액체 흡인 뒤 압력이 가라앉기를 기다리는 시간</param>
    public static bool AspirateEx(IKeytoSp13MultiChannelPipette pipette, bool[] tips, double volumeUl, int velocityUlS,
        KeytoSp13LiquidOptions options, bool useZ, int zUm, int zUmS, int settleMs, out string result)
    {
        KeytoSp13TipProfile profile = pipette.TipProfile;
        if (volumeUl <= 0 || volumeUl > pipette.MaxVolume)
        {
            result = $"용량 {volumeUl:0.##} µL 이 팁 범위 0 초과 ~ {pipette.MaxVolume} µL 밖입니다.";
            return false;
        }

        var (lag, liquid, tag) = profile.Plan(volumeUl, options);
        int[]? held = pipette.ReadPistonRaw(tips);
        if (held == null)
        {
            result = "피스톤 위치를 읽지 못했습니다.";
            return false;
        }

        double heldUl = held.Where((_, i) => i < tips.Length && tips[i]).DefaultIfEmpty(0).Max() / 100.0;
        double total = heldUl + lag + liquid + tag;
        string plan = $"선흡인 공기 {lag:0.##} + 액체 {liquid:0.##} (목표 {volumeUl:0.##}) + 후행 공기 {tag:0.##} µL";
        if (total > profile.MaxPistonUl)
        {
            result = $"{plan}, 피스톤에 이미 {heldUl:0.##} µL — 합 {total:0.##} µL 이 피스톤 한도 {profile.MaxPistonUl:0.##} µL 을 {total - profile.MaxPistonUl:0.##} µL 넘습니다.";
            return false;
        }

        result = plan;
        if (lag > 0 && !(pipette.AspirateRaw(tips, ToRaw(lag), velocityUlS) && pipette.WaitADPDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "선흡인 공기 실패");

        int returnUm = 0;
        if (useZ && !MoveToWorkZ(pipette, tips, zUm, zUmS, out returnUm))
            return Fail(ref result, "흡인 높이로 이동 실패");

        if (!(pipette.AspirateRaw(tips, ToRaw(liquid), velocityUlS) && pipette.WaitADPDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "액체 흡인 실패");
        if (settleMs > 0)
            Thread.Sleep(settleMs);

        if (useZ && !(pipette.MoveZPosition(tips, returnUm, zUmS) && pipette.WaitZAxisDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "원래 높이로 이동 실패");

        if (tag > 0 && !(pipette.AspirateRaw(tips, ToRaw(tag), velocityUlS) && pipette.WaitADPDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "후행 공기 실패");
        return true;
    }

    /// <summary>
    /// 팁 프로파일을 쓰는 토출. <see cref="AspirateEx"/> 가 같은 옵션으로 뽑은 양(후행 공기 + 액체 + 선흡인 공기)을 한 번에 내보낸다.
    /// 피스톤에 그보다 적게 들어 있는 채널이 있으면 들어 있는 만큼만 내보낸다.
    /// </summary>
    /// <param name="useZ">Z 를 움직인다. 꺼져 있으면 지금 높이에서 토출한다</param>
    /// <param name="zUm">토출할 Z 위치(µm). <paramref name="useZ"/> 가 켜져 있을 때만 쓰고, 토출 뒤 원래 높이로 돌아온다</param>
    public static bool DispenseEx(IKeytoSp13MultiChannelPipette pipette, bool[] tips, double volumeUl, int velocityUlS,
        KeytoSp13LiquidOptions options, bool useZ, int zUm, int zUmS, out string result)
    {
        var (lag, liquid, tag) = pipette.TipProfile.Plan(volumeUl, options);
        int[]? held = pipette.ReadPistonRaw(tips);
        if (volumeUl <= 0 || held == null)
        {
            result = volumeUl <= 0 ? "용량은 0 보다 커야 합니다." : "피스톤 위치를 읽지 못했습니다.";
            return false;
        }

        int wanted = ToRaw(lag + liquid + tag);
        int available = held.Where((_, i) => i < tips.Length && tips[i]).DefaultIfEmpty(0).Min();
        int amount = Math.Min(wanted, available);
        result = $"토출 {amount / 100.0:0.##} µL (후행 공기 {tag:0.##} + 액체 {liquid:0.##} + 선흡인 공기 {lag:0.##})" +
                 (amount < wanted ? $" — 피스톤에 {available / 100.0:0.##} µL 뿐이라 그만큼만" : string.Empty);
        if (amount < 1)
            return Fail(ref result, "피스톤이 비어 있습니다");

        int returnUm = 0;
        if (useZ && !MoveToWorkZ(pipette, tips, zUm, zUmS, out returnUm))
            return Fail(ref result, "토출 높이로 이동 실패");

        // 한 번 흡인 · 한 번 토출은 차단 속도를 토출 속도와 같게 둔다(SP13 매뉴얼 6.1.3.2). 범위는 컴포넌트가 맞춘다.
        if (!(pipette.DispenseRaw(tips, amount, velocityUlS, velocityUlS) && pipette.WaitADPDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "토출 실패");

        if (useZ && !(pipette.MoveZPosition(tips, returnUm, zUmS) && pipette.WaitZAxisDone(tips, MotionTimeoutMs)))
            return Fail(ref result, "원래 높이로 이동 실패");
        return true;
    }

    private static bool Fail(ref string result, string what)
    {
        result = $"{what} — {result}";
        return false;
    }

    /// <summary>
    /// 액면 감지 한 번. 압력식 배기 방식(PLLD 속도 음수)은 내보낼 공기를 먼저 흡인해 둔다:
    /// (감지 구간 / 감지 속도, 초) × |PLLD 속도| + 30 µL (SP13 매뉴얼 6.1.2).
    /// 끝나면 채널별 감지 여부(레지스터 2)와 멈춘 Z 위치를 <paramref name="result"/> 에 적는다.
    /// </summary>
    public static bool DetectLiquidLevel(IKeytoSp13MultiChannelPipette pipette, bool[] tips,
        int targetZUm, int approachUmS, int detectUmS, int depthUm, bool preAspirateAir, out string result,
        BioCore.Services.ILoggerService? logger = null)
    {
        if (detectUmS <= 0)
        {
            result = "감지 속도는 0 보다 커야 합니다.";
            return false;
        }

        if (preAspirateAir && pipette.TipProfile.Lld is { Mode: KeytoSp13LldMode.Pressure, PlldVelocity: < 0 } settings)
        {
            int air = (int)Math.Ceiling((double)depthUm / detectUmS * Math.Abs(settings.PlldVelocity) + 30);
            if (air > pipette.MaxVolume)
            {
                result = $"감지 전에 흡인할 공기 {air} µL 이 팁 최대 {pipette.MaxVolume} µL 을 넘습니다. 감지 구간을 줄이거나 감지 속도를 올리세요.";
                return false;
            }
            if (!pipette.Aspirate(tips, air, 100, 10) || !pipette.WaitADPDone(tips, MotionTimeoutMs))
            {
                result = "공기 선흡인 실패";
                return false;
            }
        }

        // 감지 전 압력을 읽어 둔다. 압력값은 채널마다 기준이 달라 감지 뒤 값과의 차이로 본다.
        KeytoSp13Snapshot? before = logger == null ? null : pipette.ReadSnapshot();

        if (!pipette.LiquidLevelDetect(tips, targetZUm, approachUmS, detectUmS, depthUm))
        {
            result = "액면 감지 명령 거부";
            return false;
        }

        // 감지 여부는 대기(WaitADPDone)가 실패 상태를 지우기 전에 읽는다. 감지되면 HSZ 축이 스스로 선다.
        bool zDone = pipette.WaitZAxisDone(tips, MotionTimeoutMs);
        long?[]? detected = pipette.ReadNodeObject(KeytoSp13Node.Adp, tips, KeytoSp13RegisterCatalog.UserIndex, 2);
        bool adpDone = pipette.WaitADPDone(tips, MotionTimeoutMs);
        long?[]? position = pipette.ReadNodeObject(KeytoSp13Node.ZAxis, tips, KeytoSp13RegisterCatalog.UserIndex, 101);

        var parts = new List<string>();
        for (int i = 0; i < tips.Length; i++)
        {
            if (!tips[i]) continue;
            string found = detected?[i] switch { 1 => "감지", 0 => "미감지", _ => "?" };
            string z = position?[i] is long um ? $"{um} µm" : "?";
            parts.Add($"{i + 1}:{found} {z}");
        }
        result = string.Join("  ", parts);

        if (logger != null)
        {
            // 감지 순간의 값이 아니라 Z 축이 선 뒤에 읽은 값이다.
            KeytoSp13Snapshot? after = pipette.ReadSnapshot();
            for (int i = 0; i < tips.Length; i++)
            {
                if (!tips[i]) continue;
                string found = detected?[i] switch { 1 => "감지", 0 => "미감지", _ => "읽지 못함" };
                string z = position?[i] is long um ? $"{um} µm" : "읽지 못함";
                int? pressureBefore = before?.Channels.ElementAtOrDefault(i)?.Pressure;
                int? pressureAfter = after?.Channels.ElementAtOrDefault(i)?.Pressure;
                string pressure = pressureAfter is int value ? value.ToString() : "읽지 못함";
                string change = pressureBefore is int b && pressureAfter is int a ? $"{b} → {a} ({a - b:+#;-#;0})" : "읽지 못함";
                string line = $"액면 감지 채널 {i + 1}: {found}, Z {z}, 압력 {pressure}, 압력 변화(감지 전 → 뒤) {change}";
                if (detected?[i] == 1) logger.LogInfo(line, LogPublisher);
                else logger.LogWarning(line, LogPublisher);
            }
        }
        return zDone && adpDone;
    }

    /// <summary>액면을 찾은 뒤 멈춘 높이에서 <paramref name="followUm"/> 만큼 더 내려가며 흡인한다. 감지 하한은 넘지 않는다.</summary>
    public static bool DetectAndAspirate(IKeytoSp13MultiChannelPipette pipette, bool[] tips,
        int targetZUm, int approachUmS, int detectUmS, int depthUm, bool preAspirateAir,
        int followUm, int volumeUl, int velocityUlS, out string result,
        BioCore.Services.ILoggerService? logger = null)
    {
        if (!DetectLiquidLevel(pipette, tips, targetZUm, approachUmS, detectUmS, depthUm, preAspirateAir, out result, logger) ||
            !pipette.UpdateProperty(PipetteProperty.PositionZ))
            return false;

        int follow = followUm, limit = targetZUm;
        int[] target = pipette.CurrentPositionZ.Select(z => Math.Min(z + follow, Math.Max(limit, z))).ToArray();
        return pipette.MoveDownZAndAspirate(tips, target, detectUmS, volumeUl, velocityUlS) &&
               pipette.WaitZAxisDone(tips, MotionTimeoutMs) && pipette.WaitADPDone(tips, MotionTimeoutMs);
    }
}
