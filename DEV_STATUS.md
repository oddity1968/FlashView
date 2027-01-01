# FlashView 개발 현황 및 멀티 PC 인수인계 보드 (`DEV_STATUS.md`)

> **이 파일은 PC를 옮겨 다닐 때 작업을 즉시 이어가기 위한 단일 기준 문서(Single Source of Truth)입니다.**
> 작업을 마치고 푸시하기 전 반드시 최신 상태로 업데이트하세요.

- **현재 개발 버전**: `v1.4.13` (`.NET 10`, `Avalonia 11.2.3`)
- **최종 업데이트**: `2027-01-02`
- **기준 아키텍처**: `Core 통합형 + 선택형 로컬 AI 모듈`

---

## 1. 완료된 최근 마일스톤

### A. 스마트 사진 정리 v2 (`Organizer/`)
- [x] **SQLite 증분 인덱스 · AI 캐시 · 영구 Undo 저널** (`Organizer/OrganizerCacheDb.cs`)
  - `(path, size, mtime)` 기반 증분 재스캔 캐시 및 `ai_cache`, 별점/채택/라벨 영구 저장, 이동/복사/리네임/시간시프트 Undo 저널
- [x] **지각 해시 & 라플라시안 초점 엔진** (`Organizer/PerceptualHasher.cs`)
  - 64-bit dHash + 2D-DCT pHash + 4×4 색상 시그니처 + 라플라시안 초점 선명도 + 노출 불량(과다/과소) 판별
- [x] **고속 스캐너 & 쌍 파일 페어링** (`Organizer/PhotoScanner.cs`)
  - 3단계 중복 해시(크기 선필터 → 128KB 부분해시 → 충돌 시만 SHA-256), 256px 다운샘플링(HEIC/RAW 포함), `RAW+JPG` / Live Photo / `.xmp` 페어링
- [x] **파일명 날짜 파서 & 오프라인 GPS 역지오코더** (`Organizer/FilenameDateParser.cs`, `Organizer/OfflineGeocoder.cs`)
  - 카카오톡(`YYYYMMDD_HHMMSSmmm`)·스크린샷·Unix ms 날짜 추출, 네트워크 없는 국내/해외 주요 도시 자동 매핑
- [x] **다차원 분류·클러스터 & 대표 컷 교체** (`Organizer/PhotoClassifier.cs`)
  - 완전중복 / 연사(Burst) / 날짜 무관(Cross-date) 유사 클러스터링, 기준(마스터) 폴더 보호, `SwapRepresentative`, 눈감김 페널티 & 얼굴초점 가중치
- [x] **실제 폴더 정리 · 일괄 리네임 · 날짜 보정 · 원클릭 Undo** (`Organizer/BatchOrganizeEngine.cs`)
  - 토큰 템플릿(`{YYYY}/{YYYY-MM}_{Location}`, `{Event}`, `{Seq3}` 등), Dry-Run 미리보기, 쌍 파일 동반 이동, 원클릭 롤백
- [x] **표준 XMP 사이드카 & 선택형 로컬 AI/FFmpeg 확장** (`Organizer/XmpSidecarService.cs`, `Organizer/OnnxRuntimeLoader.cs`, `Organizer/LocalAiAnalyzer.cs`, `Organizer/AiModuleManager.cs`)
  - `Microsoft.ML.OnnxRuntime.Managed` 경량 래퍼 + OS별 네이티브 ONNX 런타임 온디맨드 로더(`%LocalAppData%/FlashView/modules/`)
  - **YuNet ONNX** 실제 인물 수 감지(독사진/단체), 얼굴 영역 초점 선명도, 눈감김(Blink) 의심 판별
  - **MobileNetV2 ONNX** 10대 장면/사물 자동 태깅(강아지·고양이·음식·바다·산·꽃·자동차·건축·문서 등)
- [x] **4탭 통합 정리 워크스페이스 UI & 다크/라이트 시각 점검 완료** (`Organizer/OrganizerWindow.axaml`, `.cs`)
  - `탐색·필터` / `중복·유사 나란히 비교(동기화 확대)` / `고속 키보드 선별(P/X/U, 1~5, 6~9, 태그)` / `폴더·이름 정리(Dry-Run & Undo)`
  - 메인 뷰어 폴더 바로가기 스캔 연동, 폴더 드래그 앤 드롭, 우클릭 컨텍스트 메뉴, `🧠 AI 분석` 원클릭 실행 & `🧩 AI·확장` 모달
  - **이음오피스 스타일 인디고 디자인 시스템 & 2단 헤더 UI 개편** (`App.axaml`, `MainWindow.axaml`, `OrganizerWindow.axaml` — 시작 카드, 스캔 전 사이드바 자동 숨김, `ToggleButton.secondaryBtn` 곡률 통일, `2. 저장할 위치` 용어 개선)
  - **꿀뷰 스타일 폴더·압축 파일(`.zip`/`.cbz`)·만화책 뷰어 & RAW EXIF SubIFD 수정 (`v1.4.9`)** (`ArchiveImageService.cs`, `ReadingHistoryService.cs`, `FolderScannerService.cs`, `ImageDecoderService.cs`, `ExifService.cs`, `MainWindow.axaml/.cs`, `SettingsWindow.axaml/.cs`) — 하위 폴더 자연 정렬 일괄 로드, `.zip`/`.cbz` 메모리 직접 디코딩/썸네일/EXIF, 형제 폴더·압축 권 자동 이동(`Ctrl+PgDn`/`PgUp`), 두 장 보기(`D`)/우→좌(`B`)/표지 단독(`Shift+D`)/가로 폭 맞춤(`W`), 마지막 읽은 페이지 이어보기, 단일 `📂 열기` 통합 UI, 및 RAW 파일 `ExifSubIfdDirectory` 누락 폴백 수정
  - **고속 선별 스페이스바 확대 복귀 버그 수정 & 상단 파일 정보 잘림 개선 (`v1.4.13`)** (`App.axaml`, `Organizer/OrganizerWindow.axaml`, `Organizer/OrganizerWindow.axaml.cs`) — `SegTabTheme` 및 툴바·선별 버튼 `Focusable="False"`, `Window_PreviewKeyUp` 스페이스바 `KeyUp` 차단, 활성 탭 재클릭 시 `SwitchMode` 스킵으로 확대 후 즉시 축소되던 문제 해결; `TxtCullFileInfo` 고정 `MaxWidth="360"` 제거, 초점 점수 `0`(빠른 정리 모드) 생략 및 전체 정보 툴팁 추가
  - **스마트 정리 확대 기준점 수정 & 단축키 UI 실시간 동기화 (`v1.4.12`)** (`Organizer/OrganizerWindow.axaml`, `Organizer/OrganizerWindow.axaml.cs`) — `ImgHero`/`ImgCand`/`ImgCullPreview`의 `RenderTransformOrigin="0.5,0.5"` → `"50%,50%"` 수정(Avalonia 픽셀 해석 버그 해결), `고속 선별` 커서 위치 기준 확대(`Ctrl`/`Shift+휠`, 더블클릭)·패닝 클램핑·포인터 캡처 추가, `UpdateShortcutHints()`에서 상단 버튼(`채택`/`제외`/`보류`)·별점/라벨/확대 툴팁·안내 HUD(`TxtCullTechHud`) 실시간 동기화
  - **초고속 뷰어 · 스마트 정리 고속 선별 엔진 통합 & UI 다듬기 (`v1.4.11`)** (`Services/ImageDecoderService.cs`, `Services/ImageCacheService.cs`, `Services/ExifService.cs`, `Models/DecodedImage.cs`, `Models/ImageEntry.cs`, `MainWindow.axaml/.cs`, `Organizer/OrganizerItem.cs`, `Organizer/OrganizerWindow.axaml/.cs`, `SettingsWindow.axaml`) — 2560px 화면 최적화 프리뷰 + 확대 시 원본 풀해상도 자동 업그레이드, 3스레드 병렬 프리페치(`PrefetchPaths`), TIFF 오프셋 점프 RAW 내장 JPEG 고속 추출(2~3MB만 읽기), 반디뷰식 렌더 완료 대기 이동 및 100% 줌 깜빡임 제거, 4K fit-cap 수정, 소니 `.ARW` v5.01 `MagickImage.Ping` EXIF 폴백 + 120ms 패널 디바운스, 복수 폴더/시리즈 전용 자동 권 넘김(`_volumePlaylist`), 메인 뷰어·스마트 정리 필름스트립/그리드 파란 배경 및 흰색 `FocusAdorner` 제거, 스마트 정리 `고속 선별` 가상화 스트립 및 마우스 휠 사진 이동(`Ctrl`/`Shift`+휠 확대)
  - **소니 `.ARW` 등 다중 `ExifSubIfdDirectory` RAW 메타데이터 수정 (`v1.4.10`)** (`Services/ExifService.cs`, `Organizer/PhotoScanner.cs`) — `0x014A`(SubIFDs) 뒤에 위치한 `0x8769`(ExifIFD) 촬영 정보를 모두 순회하도록 수정, `HasShootingExif` 검사 및 내장 JPEG EXIF 병합 폴백 추가
  - **뷰어·하단 필름스트립 고속화 & 대문자 `.JPG` 세로 자동 회전 수정 (`v1.4.8`)** (`ImageDecoderService.cs`, `ExifService.cs`, `ThumbnailCacheService.cs`, `MainWindow.axaml.cs`) — 128KB 헤더 EXIF 고속 파싱(직접 `APP1 Exif` TIFF 리더 + XMP `tiff:Orientation` + `MagickImage.Ping` 폴백), 확장자 소문자 정규화(`.ToLowerInvariant()`)로 대문자 `.JPG`/`.WEBP`/`.GIF` 자동 회전 누락 수정, 필름스트립 IFD1 내장 썸네일 추출(이중 회전 방지), `128px` 최적화, Thumbnail-First 즉시 표시, `ScrollIntoView` 지연 실행 및 메인-필름스트립 I/O 우선순위 분리
  - **사진 정리 단축키 사용자 지정 · 도움말 최신화 · 설정 창 UI 수정 (`v1.4.8`)** (`AppSettings.cs`, `SettingsWindow.axaml/.cs`, `OrganizerWindow.axaml/.cs`, `MainWindow.axaml/.cs`) — `OrganizerDefinitions` 17종 추가 및 그룹별 충돌 검사 분리, 뷰어·정리 도움말 전면 현행화, `SettingsWindow` `ScrollViewer` 하단 잘림 수정(`Padding` → 내부 `Grid Margin="24,20,24,28"`, `ClipToBounds="True"`, 하단 바 `ZIndex="2"`) 및 `등록 상태` 카드 너비 제한(`MaxWidth="420"`)
  - **메타데이터 스캔 고속화** (`PhotoScanner.ReadMetadata` 128KB 헤더 우선 읽기 + 전체 파싱 폴백, `EnumerateFileSystemInfos` 단일 패스 열거, `OrganizerCacheDb` `has_visual` 플래그 기반 빠른 스캔 캐시 & 자동 업그레이드)
  - **FFmpeg 원클릭 PowerShell/Homebrew 자동 설치** (`AiModuleManager.InstallFfmpegAsync`), **되돌리기(Undo) 실시간 진행률 표시** (`BatchOrganizeEngine.UndoBatchAsync`), **`{Type}` 제거 및 `{Ext}` 확장자 폴더 토큰 단일화**
  - **세로 JPG/RAW 내장 JPEG Skia 네이티브 고속 회전** (`ImageDecoderService.OrientBitmap` — `Magick.NET` 우회 없이 `Skia (Native · AutoOrient)`로 즉시 표시)
  - **`⚡ 빠른 정리` 메타데이터 전용 초고속 스캔** (`PhotoScanner.ScanAsync(..., fastMetadataOnly: true)`, `OrganizerWindow.BtnFastScan`) — 시각 해시·중복 해시·AI 일괄 추론을 건너뛰고 EXIF 날짜·장소·쌍 파일만 즉시 수집
  - **메인 뷰어 RAW 내장 JPEG 즉시 표시 + SIMD(`Span.IndexOf` + `ArrayPool`) 고속 추출** (`ImageDecoderService.TryDecodeFullRawEmbedded`, `SettingsWindow` 토글 `PreferFastRawPreview`)
  - **RAW 내장 JPEG 즉시 추출** (`ImageDecoderService.TryDecodeRawEmbeddedPreview`) + 비교/선별 40장 LRU 프리뷰 캐시 & 인접 컷 백그라운드 프리페치
  - **EXIF 세로 회전 자동 보정** (`ImageDecoderService.DecodeThumbnail`, `TryDecodeRawEmbeddedPreview`) — JPG/WebP/RAW 내장 미리보기 썸네일 정방향 표시
  - **복수 폴더 동시 선택·드래그 앤 드롭 통합 스캔** (`PhotoScanner.NormalizeRootFolders`, `OrganizerWindow.RunScanAsync`) — 중첩 폴더 자동 중복 제외
  - **확장자별 폴더 분리(`{Ext}`)**, **사용자 정의 폴더·파일명 프리셋 CRUD(SQLite)**, **내장 사용 설명서·워크플로우 가이드(`❓ 도움말` / `F1`)**

### B. 멀티 PC 개발 및 자동 CI 구조
- [x] `global.json` (.NET 10 고정), `.gitattributes`, `.gitignore`, `FlashView.sln`
- [x] 공용 xUnit 테스트 스위트 (`tests/FlashView.Tests/OrganizerCoreTests.cs` — 코어 정리 + 로컬 AI 캐시/스마트뷰/눈감김 페널티 통합 검증)
- [x] 멀티 OS 자동 CI 활성화 (`.github/workflows/ci.yml` — Win/macOS/Linux 빌드+테스트 & Windows 최신 검증 스냅샷 아티팩트, `.github/workflows/release.yml` — 릴리스 테스트 게이트 포함)
- [x] PC 전환 스크립트 (`scripts/bootstrap-pc.ps1`, `scripts/sync-start.ps1`, `scripts/sync-end.ps1`) & `publish-release.ps1` 경로 이식성 개선

---

## 2. 다음 작업 백로그 (다음 세션에서 바로 이어할 항목)

1. **고객 셀렉 JPG / 파일명 번호 기반 RAW 원본 추출기 (`v1.5.0` 검토 중)**:
   - 셀렉된 JPG 폴더·카톡/문자 파일명(또는 뒷자리 숫자)·`P` 채택 목록을 기준으로 하위 RAW 폴더(`ARW`/`CR3`/`NEF` 등) 및 `.xmp` 매칭·누락 검증·복사/이동/NTFS 하드링크(0바이트) 추출 설계 확정
2. **실제 대용량 사진 폴더 실사용 테스트 & 피드백 반영**:
   - 수천 장(HEIC/RAW/동영상/인물/풍경 혼합) 폴더로 `OrganizerWindow` 4개 탭 및 `[🧠 AI 분석]` 실사용 점검
   - 필요 시 인물 얼굴 바운딩 박스 오버레이 표시 토글 또는 얼굴 임베딩(ArcFace 등) 기반 동일 인물 클러스터링 확장 검토
3. **선택형 로컬 OCR / CLIP 확장 슬롯 고도화**:
   - 스크린샷·영수증 내 텍스트 검색용 경량 ONNX OCR 모델 연동 여부 결정

---

## 3. 새 PC에서 바로 이어하기 명령어

```powershell
# 최초 1회 (새 PC)
git clone https://oddity1968@github.com/oddity1968/FlashView.git
cd FlashView
.\scripts\bootstrap-pc.ps1

# 작업 시작 시 (항상 최신 검증 빌드 기반)
.\scripts\sync-start.ps1

# 작업 종료 후 다른 PC로 이동 전
.\scripts\sync-end.ps1 -Message "작업 요약"
```
