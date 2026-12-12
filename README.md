# Volume Booster

원하는 앱만 골라서 Windows 볼륨 100%를 넘겨 **최대 400%**까지 키우는 트레이 앱입니다. Audio Tower 없이 단독으로 실행합니다.

## 실행 조건

- Windows x64 빌드 **20348 이상**과 [.NET 10 데스크톱 런타임 x64](https://dotnet.microsoft.com/download/dotnet/10.0)가 필요합니다. 일반 PC에서는 Windows 11을 권장합니다. Windows 10 22H2(빌드 19045)는 최소 빌드보다 낮습니다. `winver`에서 빌드 번호를 확인하세요.
- 빌드 기준은 Microsoft의 [앱별 루프백 캡처 사양](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ns-audioclientactivationparams-audioclient_process_loopback_params)을 따릅니다. 앱별 출력 변경에는 Windows 비공개 API인 `Windows.Media.Internal.AudioPolicyConfig`도 사용합니다. Windows 업데이트로 이 API가 바뀌면 최소 빌드를 충족해도 증폭이 작동하지 않을 수 있습니다.
- 현재 듣는 장치 외에 사용하지 않는 출력 장치가 하나 더 필요합니다. 여분의 디지털 출력이 있으면 별도 드라이버 없이 쓸 수 있습니다. 출력이 하나뿐이라면 별도의 가상 오디오 장치를 준비하세요.

소스에서 처음 실행할 때는 [빌드 및 설치](#빌드-및-설치)를 먼저 진행하세요.

## 동작 방식

```
부스트할 앱 ──(앱별 출력 장치 변경)──▶ 쓰지 않는 장치 (예: Realtek Digital Output, 자동 음소거)
     │
     └─ 앱별 루프백 캡처 ─▶ 게인(최대 ×4) ─▶ 리미터 ─▶ 실제 스피커
```

- Windows의 **앱별 출력 장치** 기능(설정 > 소리 > 볼륨 믹서와 같은 기능)으로 원래 소리를 쓰지 않는 "우회 장치"로 보냅니다. 우회 장치는 부스트하는 동안 음소거됩니다.
- **앱별 루프백 캡처**(process loopback)로 그 앱의 소리만 받아서 증폭한 뒤 실제 출력 장치로 재생합니다. 이 캡처는 앱의 볼륨 믹서 값은 반영하지만 장치 음소거와는 무관하게 동작합니다.
- 리미터가 출력이 0.95(약 −0.4 dBFS)를 넘지 않게 눌러 줍니다. 그래서 이미 큰 소리를 400%로 올리면 찢어지는 대신 압축되는데, 체감 음량은 4배보다 덜 커집니다.
- 퍼센트는 파형 진폭 기준입니다. 200%는 +6 dB, 400%는 +12 dB입니다.

## 사용법

1. `publish\VolumeBooster.exe`를 실행합니다(.NET 10 데스크톱 런타임 필요). 트레이에 스피커+ 아이콘이 생깁니다.
2. 소리를 낸 적 있는 앱이 목록에 나타납니다. 앱 옆 슬라이더를 움직이면 그 앱만 부스트되고, 체크를 끄면 원래 소리로 돌아갑니다.
3. **모든 앱 부스트**를 켜면 개별 부스트를 켜지 않은 모든 앱에 그 값이 적용됩니다.
4. **우회 장치**는 기본값 "자동"이면 Digital Output/S/PDIF를 우선 고르고, 없으면 현재 출력이 아닌 다른 장치를 고릅니다. 실제로 소리를 듣는 장치를 고르면 안 됩니다.
5. 창을 닫으면 트레이로 숨겨집니다. 완전히 끄려면 트레이 아이콘 → **종료**를 누릅니다. 종료할 때 부스트했던 앱의 출력을 복구합니다. 먼저 종료된 앱은 아래 복구 절차를 참고하세요.
6. 트레이 메뉴의 **Windows 시작 시 실행**을 켜면 로그인할 때 트레이로 시작합니다.

## 저장 정보와 복구

오디오는 PC에서 처리합니다. 앱은 재생음을 파일로 저장하거나 서버로 전송하지 않습니다. 다음 정보는 현재 Windows 사용자 계정에 남습니다.

| 위치 | 저장하거나 변경하는 내용 |
|---|---|
| `%APPDATA%\VolumeBooster\settings.json` | 프로세스 이름별 부스트 설정과 우회 장치 선택 |
| `%APPDATA%\VolumeBooster\routed.json` | 복구할 앱 이름, 우회 장치 ID와 음소거 상태 |
| `HKCU\Software\Microsoft\Multimedia\Audio\DefaultEndpoint` | Windows가 기억하는 앱별 출력 설정. 종료 시 복구 목록에 남은 앱에서 우회 장치를 가리키는 값과 해당 부가 값만 정리합니다. |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | 자동 시작을 켜거나 끌 때 `VolumeBooster` 항목을 추가하거나 삭제합니다. |

증폭 엔진은 시작 시 Windows의 비공개 출력 제어 인터페이스를 열 수 있는지 확인합니다. 이 확인에 실패하면 증폭을 시작하지 않습니다. 정상 종료 시 실행 중인 앱은 기존 출력으로 돌려놓습니다. 먼저 종료된 앱은 Windows 오디오 서비스가 이전 설정을 메모리에 유지할 수 있어 재실행이나 재부팅이 필요할 수 있습니다.

### 소리가 돌아오지 않을 때

1. Volume Booster를 다시 열고 해당 앱의 부스트와 **모든 앱 부스트**를 끈 다음 그 앱에서 소리를 재생하세요. 복구 기록이 남아 있다면 우회 출력을 해제하고 기존 음소거 상태 복원을 시도합니다. 강제 종료 전의 사용자 지정 출력은 다시 선택해야 할 수 있습니다.
2. Windows **설정 → 시스템 → 소리 → 볼륨 믹서**에서 해당 앱의 출력 장치와 음소거 상태를 확인하세요. 필요하면 앱을 다시 시작하거나 Windows를 재부팅하세요.
3. 마지막 수단으로 트레이 앱과 Audio Tower를 종료하고 실행 파일이 있는 폴더에서 `.\VolumeBooster.exe --reset`을 실행하세요. **확인 창에서 승인하면 직접 지정한 설정을 포함해 모든 앱의 출력 선택을 초기화합니다.** 초기화에 실패하면 볼륨 믹서에서 직접 복구하세요.

## 제한 사항

- 부스트된 소리는 앱이 직접 낼 때보다 **약 70 ms 늦게** 들립니다(실측 66–77 ms, 아래 "지연" 참고). 영상에서 입 모양과 소리가 살짝 어긋나는 게 느껴질 수 있습니다.
- 앱 안에서 출력 장치를 "기본값"이 아닌 특정 장치로 고정한 앱(예: Discord 출력 장치를 직접 지정한 경우, 일부 게임이나 DAW)은 옮겨지지 않습니다. 앱 설정에서 출력 장치를 "기본값"으로 두세요.
- 같은 실행 파일을 쓰는 프로세스는 함께 옮겨집니다(Windows가 실행 파일 단위로 기억하기 때문).
- DRM으로 보호된 오디오는 캡처가 막혀 부스트되지 않을 수 있습니다.

## 지연

`VolumeBooster.SelfTest latency`로 이 PC(Realtek 스피커, 우회 장치 Realtek Digital Output)에서 잰 값입니다. 테스트음이 시스템 시계 기준으로 0.5초마다 "삑"을 내고, 실제 스피커 출력에서 그 소리가 나온 시각을 같은 시계로 잽니다.

| 단계 | 추가 지연 |
|---|---|
| Windows 앱별 캡처(process loopback)가 소리를 넘겨주기까지 | 약 15 ms (줄일 수 없음, 이벤트 방식은 더 느림) |
| 지터 버퍼 + 출력 버퍼 + 스피커 장치 | 나머지 |
| **합계 (기본값 15/60/25/20)** | **66–77 ms, 15초 측정에서 끊김 0** |

이전 기본값(30/150/50/30)은 약 90 ms였습니다. 프리버퍼를 10–12 ms로 줄이면 15초에 1–6번 끊겨서 쓰지 않습니다. 끊김이 생기면 그 앱의 프리버퍼가 5 ms씩(최대 40 ms) 늘어나므로, 바쁜 PC에서는 지연이 조금 늘어나는 대신 소리가 안정됩니다. 시작 직후 1초 안에 생긴 끊김으로는 늘리지 않습니다. 값 비교는 `latency <프리버퍼> <지연상한> <트림목표> <출력버퍼> <캡처버퍼>`로 할 수 있습니다.

## 빌드 및 설치

Windows에서 .NET 10 SDK를 설치하고 저장소 루트의 PowerShell에서 실행합니다. WSL에서는 Windows 드라이브에 저장소를 두고 `dotnet` 대신 `dotnet.exe`를 사용합니다.

```powershell
dotnet build VolumeBooster.slnx -c Release
dotnet test tests/VolumeBooster.Tests -c Release
dotnet publish src/VolumeBooster -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
.\publish\VolumeBooster.exe
```

바탕화면에 설치하려면 트레이 메뉴에서 **종료**한 뒤 PowerShell 7에서 `pwsh -File scripts/install-desktop.ps1 -Launch`를 실행하세요. 스크립트는 앱과 라이선스 파일을 `%LOCALAPPDATA%\Programs\VolumeBooster`에 설치하고 `Volume Booster.lnk`를 갱신합니다.

### 호환성 및 실제 장치 테스트

`dotnet run --project tools/VolumeBooster.SelfTest -- policy-check`는 소리를 재생하거나 출력 설정을 바꾸지 않고 Windows 출력 제어 인터페이스에 연결할 수 있는지 검사합니다. 개별 앱의 출력 전환 성공 여부는 해당 앱이 재생 중일 때 확인해야 합니다.

`dotnet run --project tools/VolumeBooster.SelfTest`는 실제 출력 장치와 앱별 라우팅을 사용합니다. 테스트 전에 스피커 음량을 낮추고 다른 재생을 중지하세요.

`VolumeBooster.SelfTest`는 997 Hz 작은 테스트음(진폭 0.02)을 약 15초 동안 재생합니다. 그 소리를 200% / 400% / 50%로 부스트한 뒤 실제 출력 장치의 루프백에서 레벨 비율을 재고(허용 오차 ±20%), 종료 후 원래 장치로 돌아왔는지 확인합니다. 테스트음은 `dotnet.exe`로 따로 띄웁니다. 앱별 출력 장치가 실행 파일 단위라서, 같은 exe로 띄우면 측정하는 쪽까지 함께 옮겨지기 때문입니다.

| 경로 | 내용 |
|---|---|
| `src/VolumeBooster.Core/Interop/` | process loopback 활성화, 앱별 출력 장치(AudioPolicyConfig) |
| `src/VolumeBooster.Core/Audio/` | 앱별 캡처, 믹서(지터 버퍼 15 ms부터 끊기면 자동 증가, 지연 상한 60 ms), 리미터, 세션 스캐너 |
| `src/VolumeBooster.Core/BoostEngine.cs` | 전용 MTA 스레드에서 1초마다 세션 스캔 → 옮기기/되돌리기 → 출력 관리 |
| `src/VolumeBooster/` | WinForms 트레이 UI |
| `tools/VolumeBooster.SelfTest/` | 하드웨어 종단 간 테스트와 진단 명령(`policy <pid>`, `devices`, `playtest`) |

## Audio Tower 연동

트레이 앱은 Audio Tower를 설치하거나 실행할 필요가 없습니다. 반대로 Audio Tower는 이 저장소에서 별도로 빌드하는 `VolumeBooster.ConsoleHost.exe`를 앱별 믹서와 소리 지도에 사용합니다. 트레이 앱을 설치해도 Audio Tower에 포함된 호스트가 자동으로 교체되지는 않습니다.

`src/VolumeBooster.ConsoleHost`는 Audio Tower가 시작하는 .NET 10 보조 프로세스입니다. 로컬 표준 입출력으로 장치 ID·세션별 조절 요청을 받고, RMS와 앱별 음량 및 증폭 상태를 보냅니다. 소리 데이터는 보내지 않습니다. Audio Tower의 증폭 설정은 세션에만 적용하고 기존 트레이 프리셋은 보존합니다. 트레이 앱과 동시에 증폭하지 않습니다.

Audio Tower 연동에서는 가상 마이크에 재생음이 섞이지 않도록 이름에 CABLE, Virtual, VB-Audio가 들어가는 장치를 우회 후보에서 제외합니다. 지정한 장치가 사라지면 다른 장치로 자동 전환하지 않습니다. 장치를 지정하지 않은 경우에는 디지털 출력만 자동으로 선택합니다. 호스트를 빌드하려면 다음 명령을 실행하세요.

```powershell
dotnet publish src/VolumeBooster.ConsoleHost -c Release -r win-x64 --self-contained false -o publish/console
```

## 라이선스 및 배포

Volume Booster는 [MIT 라이선스](LICENSE)를 따릅니다. NAudio.Core와 NAudio.Wasapi의 저작권과 사용 조건은 [서드파티 고지](THIRD_PARTY_NOTICES.md)에 있습니다.

실행 파일을 배포할 때는 해당 출력 폴더의 `LICENSE`와 `THIRD_PARTY_NOTICES.md`를 함께 제공하세요. 트레이 앱은 `publish`, Audio Tower용 호스트는 `publish\console`에 생성됩니다. 각 폴더에서 해당 EXE와 고지 파일 두 개만 배포하면 됩니다.
