namespace Pipette.Keyto;

/// <summary>시퀀스 · 레지스터 백업의 기본 폴더. 실행 폴더에 쓸 수 없는 설치도 있으므로 앱이 시작할 때 정한다.</summary>
public static class KeytoPaths
{
    public static string DataRoot { get; set; } = AppContext.BaseDirectory;
}
