# KM Bridge (Agent CLI Hub App)

멀티페어링 블루투스 마우스(예: Samsung SM-M1300QB)의 기기 전환을 감지하여, **A PC(동글 마우스 + 키보드)**의 키보드 입력을 사내 LAN 또는 Tailscale VPN으로 연결된 **B·C PC(1:N)**로 자동 전달하는 Windows 11 전용 Agent CLI Hub 앱입니다.

## 주요 기능
- **A PC 자동 지정:** 현재 PC의 사내 IP와 Tailscale IP를 자동 감지
- **1:N 대상 PC 관리 & 자동 폴백:** 각 대상별 우선 IP(사내망) 미응답 시 Tailscale IP로 자동 전환
- **즉시 복귀:** A PC 동글 마우스를 움직이거나 클릭하면 지연 없이 로컬 키보드로 복귀 (비상 복귀: `Ctrl + Alt + Home`)
- **원클릭 배포:** 대상 PC별 `KmBridge.exe` + `kmbridge.json` 자동 생성 및 탐색기 열기 버튼 제공
- **작업 스케줄러 연동:** Hub UI에서 Windows 로그인 시 자동 실행(`KmBridge-Host`) 등록/해제

## 설치 및 사용 방법 (Agent CLI Hub)
1. **GitHub 저장소 또는 Release ZIP으로 설치:**
   - Agent CLI Hub → **앱스** → **새 앱 추가**에서 이 저장소 또는 릴리즈 ZIP을 설치합니다.
2. **A PC 설정:**
   - 앱을 실행하고 대상 PC(B, C...)의 사내 IP와 Tailscale IP를 입력한 뒤 **설정 저장 및 즉시 적용**을 누릅니다.
   - 필요 시 **자동 실행 PowerShell 적용** 및 **방화벽 UDP 허용**을 누릅니다.
3. **B·C PC 배포:**
   - 앱 하단의 **폴더 열기** 버튼으로 생성된 폴더를 해당 PC에 복사하고, 방화벽 UDP 49150 허용 후 `KmBridge.exe`를 실행합니다.

## 엔진 직접 빌드 (.NET 10 SDK)
```powershell
dotnet publish .\engine\KmBridge.csproj -c Release -o .\bin
```
