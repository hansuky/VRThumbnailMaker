# VR Thumbnail Maker

로컬 드라이브와 SMB NAS에 저장된 VR180 SBS 및 일반 2D 영상에서 썸네일과 애니메이션 미리보기를 만드는 Windows 데스크톱 앱입니다.

## 현재 상태

Windows x64에서 FFmpeg 7.1.x 공유 DLL을 사용해 원본과 보정 영상을 비교하고 네 가지 출력 유형을 한 번에 생성할 수 있습니다. 로컬 검증에서는 MP4의 H.264, HEVC, AV1과 NVIDIA NVDEC·D3D11VA·CPU 디코딩을 확인했습니다. NAS 대량 작업과 외부 플레이어 호환성은 사용 환경에서 별도로 검증해야 합니다. [런타임 설치와 검증](docs/native-media.md)

- 원본 SBS와 보정 결과를 같은 시점에서 비교하고, 재생 중이나 일시 정지 상태에서 FOV, 시점, 중앙부 배율 및 좌우·방사형 주변부 보정을 조절합니다.
- VR 미리보기의 상세 설정에서 스테레오 배치, 입력 투영, 출력 투영을 독립적으로 선택합니다. 예를 들어 **SBS 등거리 원통형 180°**와 **광각 파노라마 150°**를 조합하면 파니니 투영으로 주변부 늘어짐을 줄일 수 있습니다.
- Cubemap과 EAC는 FFmpeg v360의 기본 3×2 배치를 지원합니다. 렌즈 중심과 반경, 오른쪽 눈의 개별 렌즈 보정 및 원본 가장자리 마스크를 조절할 수 있습니다.
- 정적 Contact Sheet는 JPEG 또는 PNG로 저장합니다. 장면 전환, 영상 구간, 움직이는 Contact Sheet는 WebP, GIF 또는 MP4로 저장합니다.
- Skip 정책으로 기존 파일을 유지하면, 로컬에 생성 기록이 있는 출력은 현재 설정과 비교합니다. 설정이 달라졌거나 기록을 확인할 수 없는 경우 로그에 표시합니다.
- Windows 네트워크 드라이브와 UNC 경로의 영상을 직접 읽고, 필요한 시점으로 탐색합니다. 원본 파일은 읽기 전용으로 다룹니다.
- 일괄 작업의 진행률과 오류를 확인하고, 출력 유형별 파일명과 저장 위치, 기존 파일 처리 정책을 설정합니다.
- 작업 큐와 이력을 SQLite에 저장하고 중단된 출력을 다시 실행할 수 있습니다. 목록 썸네일과 메타데이터는 원본 크기 및 수정 시간을 기준으로 캐시합니다.

## Portable 실행 및 배포

ZIP을 푼 뒤 `VRThumbnailMaker.App.exe`를 실행합니다. Framework-dependent 후보는 .NET 8 Desktop Runtime x64가 필요합니다. Self-contained 후보에 .NET 런타임이 포함됩니다. 영상 처리용 FFmpeg DLL은 두 패키지에서 별도로 준비합니다. 후보 산출물은 Git에서 제외되는 `artifacts/`에 생성합니다. [사용자 가이드](docs/user-guide.md) · [타사 고지](docs/third-party-notices.md)

```powershell
./scripts/Publish-Portable.ps1 -Mode FrameworkDependent
./scripts/Publish-Portable.ps1 -Mode SelfContained
```

## 빌드 및 테스트

Windows x64에서 .NET 8을 대상으로 빌드합니다. Visual Studio 2022에서는 **.NET 데스크톱 개발** 워크로드가 설치된 환경에서 [솔루션](VRThumbnailMaker.sln)을 엽니다. 명령줄에서는 저장소 루트에서 다음을 실행합니다.

```powershell
dotnet restore VRThumbnailMaker.sln
dotnet build VRThumbnailMaker.sln --no-restore
dotnet test VRThumbnailMaker.sln --no-build --no-restore
```

기본 테스트에는 SQLite x64 메모리 연결 검사가 포함됩니다. FFmpeg·GPU·NAS 통합 테스트는 [별도 입력과 환경 변수](docs/native-media.md#재현)를 지정해 실행합니다.

## 프로젝트 구성

| 프로젝트 | 담당 영역 |
|---|---|
| App | WPF 화면과 MVVM |
| Core | 공통 모델, 계약, 작업 및 파일명 정책 |
| Media | FFmpeg 디코딩, VR 보정, Direct3D 11 렌더링, 출력 인코딩 |
| Infrastructure | 파일 시스템, 하드웨어 감지, JSON 설정, SQLite 캐시 |
| Tests | 단위 및 통합 테스트 |

[요구사항](docs/requirements.md) · [아키텍처](docs/architecture.md) · [Phase 7 검증](docs/phase7-validation.md) · [작업 지침](AGENTS.md)
