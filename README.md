# FlashView

초고속 크로스플랫폼 데스크톱 이미지 뷰어 · 사진 편집기 · 스마트 사진 정리기 (`.NET 10` · `Avalonia UI` · Windows / macOS / Linux)

## 주요 기능
- **초고속 뷰어**: Skia 네이티브 고속 디코딩 + Magick.NET 유니버설 포맷(`HEIC`, `AVIF`, `WebP`, `RAW`, `PSD`, `TIFF`, `GIF`), 프리페치 캐시, 필름스트립·그리드·EXIF 패널
- **사진 편집기**: 노출·색감·자르기·회전·리사이즈
- **스마트 사진 정리 v2 (`Core 통합형 + 선택형 AI 모듈`)**:
  - **SQLite 증분 캐시 & 고속 스캔**: 재스캔 즉시 적중, 3단계 중복 해시(크기→부분해시→SHA-256), `RAW+JPG` / Live Photo / `.xmp` 쌍 페어링
  - **중복 · 유사 · 연사 나란히 비교**: `dHash` + `2D-DCT pHash` + 라플라시안 초점 분석, 동기화 100%/200% 확대, 대표 컷 원클릭 교체, 기준(마스터) 폴더 자동 보호
  - **고속 키보드 선별 (Culling)**: `P`(채택) / `X`(제외) / `U`(보류), 별점 `1~5`, 컬러 라벨, Lightroom/Bridge 호환 `.xmp` 사이드카 저장
  - **실제 폴더 정리 · 일괄 리네임 · 원클릭 Undo**: EXIF/장소/이벤트 토큰 템플릿, 파일명 날짜 복구(카카오톡·스크린샷), 시차 보정, Dry-Run 미리보기 & 영구 Undo 저널
  - **선택형 확장 모듈**: 기본 앱을 가볍게 유지하고 FFmpeg 동영상 썸네일 및 로컬 AI ONNX 모델팩을 필요 시 별도 연동

---

## 멀티 PC 개발 워크플로우

어느 컴퓨터에서 작업하든 항상 최신 검증 빌드 위에서 바로 이어서 개발할 수 있도록 자동화 스크립트와 CI가 구성되어 있습니다.

### 1. 새 PC 최초 1회 세팅
```powershell
git clone https://oddity1968@github.com/oddity1968/FlashView.git
cd FlashView
.\scripts\bootstrap-pc.ps1
```

### 2. 작업 시작 (PC 이동 후)
```powershell
.\scripts\sync-start.ps1
```
- `origin/main` 최신 코드를 fast-forward 동기화하고, 최근 CI 상태·빌드·`dotnet test` 검증 후 `DEV_STATUS.md` 인수인계 보드를 출력합니다.

### 3. 작업 종료 (다른 PC로 이동 전)
1. `DEV_STATUS.md`에 진행/완료 내역과 다음 작업을 간단히 업데이트합니다.
2. 아래 명령으로 빌드·테스트 검증 후 안전하게 푸시합니다:
```powershell
.\scripts\sync-end.ps1 -Message "feat: 변경 내용 요약"
```

### 빌드 & 테스트 명령어
```powershell
dotnet build FlashView.sln
dotnet test FlashView.sln
dotnet run --project FlashView.csproj
```

### 정식 릴리스 배포 (Windows · macOS · Linux)
`FlashView.csproj`의 `<Version>`을 올린 뒤 태그를 푸시하면 GitHub Actions(`.github/workflows/release.yml`)가 3개 OS 단일 실행파일을 빌드·스모크 테스트 후 GitHub Release에 자동 업로드합니다:
```powershell
git tag v1.4.0
git push origin v1.4.0
```
