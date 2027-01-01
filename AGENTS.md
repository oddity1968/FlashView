# FlashView — 공용 프로젝트 개발 및 멀티 PC 인수인계 규칙

이 파일은 Git에 포함되어 **어느 컴퓨터에서 작업하든** 개발자와 AI 에이전트가 동일한 최신 빌드와 맥락 위에서 개발을 이어가기 위한 공용 규칙입니다.
*(PC별 멀티 계정 격리 설정은 각 PC 로컬 전용 `GEMINI.md`에 유지하며 `.gitignore`로 제외됩니다.)*

---

## 1. 세션 시작 프로토콜 (어느 PC에서든 필수)
새 PC나 새 대화에서 작업을 시작할 때 반드시 아래 순서를 따릅니다.
1. `DEV_STATUS.md`를 먼저 읽어 현재 버전, 완료 항목, 진행 중/다음 작업, 아키텍처 결정을 파악합니다.
2. 터미널에서 `.\scripts\sync-start.ps1`을 실행해 `origin/main` 최신 코드를 `fast-forward`로 동기화하고 빌드·테스트 통과 상태를 확인합니다.
   - 네트워크가 제한된 환경에서는 `git status`와 `dotnet test FlashView.sln --no-restore`로 로컬 상태를 먼저 확인합니다.

## 2. 세션 종료 프로토콜 (PC 이동 전 필수)
작업을 마치고 다른 PC로 이동하기 전 반드시 아래를 수행합니다.
1. `dotnet build FlashView.sln` 및 `dotnet test FlashView.sln` 통과 확인 (실패 상태로 푸시 금지).
2. `DEV_STATUS.md`의 **최근 작업 내역 / 다음 할 일 / 알려진 이슈**를 최신 상태로 갱신.
3. `.\scripts\sync-end.ps1 -Message "커밋 메시지"` (또는 커밋 후 `git push origin main`)로 원격 반영.
   - 푸시 시 GitHub Actions(`.github/workflows/ci.yml`)가 Windows/macOS/Linux 3개 OS에서 자동 빌드·테스트를 수행하고, Windows 최신 검증 스냅샷(`FlashView-dev-latest-win-x64`)을 아티팩트로 보관합니다.

## 3. 핵심 아키텍처 원칙
- **단일 앱 구조 (`Core 통합형 + 선택형 AI 모듈`)**:
  - Core 기능(SQLite 증분 캐시, dHash/pHash/라플라시안, 오프라인 GPS, XMP 사이드카, Dry-Run/Undo 정리)은 가볍게 기본 앱에 통합합니다.
  - 무거운 AI 모델(ONNX)과 FFmpeg는 기본 바이너리에 넣지 않고 `%LocalAppData%/FlashView/modules/`에 선택형으로 분리합니다.
- **폴더 퍼스트 & 안전성 (Folder-First & Reversible)**:
  - 디스크를 변경하는 모든 정리 작업은 반드시 `BatchOrganizeEngine`의 Dry-Run 미리보기와 `OrganizerCacheDb`의 Undo 저널을 거쳐야 합니다.
  - 삭제는 항상 OS 휴지통(`FileOperationService.DeleteToRecycleBin`)을 사용합니다.
- **이식성 (Zero Machine-Specific Paths)**:
  - 코드·스크립트에 특정 사용자 홈 경로(`C:\Users\...`)를 절대 하드코딩하지 않습니다.
- **계정 격리**:
  - 이 저장소의 로컬 작성자는 `oddity1968`이며, `git config --global`이나 `gh auth switch`를 절대 실행하지 않습니다.

## 4. 정식 릴리스 프로토콜 (매번 필수 준수 순서)
새 버전을 GitHub Releases에 배포할 때는 반드시 아래 순서를 지킵니다.
1. **소스·문서 선반영**: `FlashView.csproj`(`<Version>`), `README.md`, `DEV_STATUS.md` 등 모든 변경 사항을 먼저 커밋하고 `origin/main`에 푸시합니다. (작업 트리가 깨끗해야 함)
2. **무결성·기능 검증**: `dotnet build FlashView.sln -c Release` 및 `dotnet test tests/FlashView.Tests/FlashView.Tests.csproj -c Release` 통과를 확인합니다.
3. **최신 커밋 기준 태그 생성·푸시**: 최신 `main` 커밋에 `vX.Y.Z` 태그를 생성·푸시합니다. (GitHub이 해당 태그 기준으로 `Source code (zip/tar.gz)`를 자동 첨부함)
4. **전 OS 바이너리 + 체크섬 동시 업로드**: Windows(`win-x64` `.exe` + `.zip`), macOS(`osx-arm64`, `osx-x64`), Linux(`linux-x64`), `SHA256SUMS.txt`를 모두 함께 릴리스에 업로드합니다. (`.\publish-release.ps1 -UploadToGitHub`)
