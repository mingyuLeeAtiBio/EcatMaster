# Devices.Keyto

Keyto SP13 다채널 헤드(SP13 + HSZ 축 + 스프레더)의 드라이버와 제어 화면.
`ATI_BIO_MVVM` 저장소의 `Library/Components/Pipette/Pipette.Keyto` (커밋 `0fd314db`)에서 옮겨 왔다.
원본의 이후 수정은 자동으로 들어오지 않는다. 비교하기 쉽게 네임스페이스와 파일 이름은 그대로 두었다.

원본과 다른 점

- `Compat/` — BioCore · Pipette.Core 대신, 쓰는 형식만 같은 이름으로 둔 호환 계층
- `Transport/` — `SerialPort` 를 `ISpreaderPort` 뒤로 옮기고 가상 장치(`SIM` 포트)를 더했다
- `TryStop()` — 정지 전달 여부를 돌려준다. 앞의 정지가 실패해도 나머지를 보내고, 응답 없는 읽기가 재시도로 정지를 늦추지 않는다
- 로그 표를 화면에서 뺐다. 앱의 공통 로그가 대신한다
- 시퀀스 · 레지스터 백업 폴더를 `KeytoPaths.DataRoot` 로 정한다
