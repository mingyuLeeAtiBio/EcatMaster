namespace Pipette.Keyto.Protocols;

/// <summary>수신 버퍼에서 프레임을 꺼내 본 결과. 원본은 KeytoOemProtocol.cs 에 있다.</summary>
public enum KeytoFrameExtractStatus
{
    NeedMoreData,
    InvalidFrameRemoved,
    FrameExtracted,
}
