namespace Pipette.Keyto.Models;

/// <summary>한 축의 이동 명령. 단위는 µm, µm/s, µm/s².</summary>
/// <param name="Position">목표 위치. <paramref name="Relative"/> 이면 지금 위치에서의 거리</param>
public sealed record KeytoSp13StageMove(double Position, double Velocity, double Acceleration, bool Relative);

/// <summary>
/// 시퀀스의 X · Y 이동 스텝이 쓰는 바깥 축. X 는 위에서 헤드를 옮기는 축, Y 는 바닥에서 움직이는 축이다.
/// 헤드 드라이버는 모터를 모르므로 두 장비를 함께 쓰는 앱이 구현한다.
/// </summary>
public interface IKeytoSp13Stage
{
    /// <summary>지금 축을 쓸 수 없는 이유(연결 안 됨 · 서보 꺼짐 등). 쓸 수 있으면 null.</summary>
    string? GetProblem(bool usesX, bool usesY);

    /// <summary>서 있는 축의 지금 위치(µm). 서보가 꺼져 있어도 읽는다. 읽지 못했으면 이유를, 읽었으면 null 을 준다.</summary>
    string? ReadPosition(bool usesX, bool usesY, out double xUm, out double yUm);

    /// <summary>
    /// 이동을 시작하고 도착할 때까지 기다린다. 둘 다 주면 함께 출발한다. null 인 축은 움직이지 않는다.
    /// 취소 · 실패 · 시간 초과이면 축을 세우고 false. 작업 스레드에서 부른다.
    /// </summary>
    /// <param name="detail">도착 위치 또는 실패 이유</param>
    bool Move(KeytoSp13StageMove? x, KeytoSp13StageMove? y, Func<bool> isCancelled, out string detail);
}
