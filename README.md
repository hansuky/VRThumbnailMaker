# VR Thumbnail Maker

로컬 드라이브와 SMB NAS에 저장된 대용량 VR 영상에서 썸네일과 애니메이션 미리보기를 만드는 Windows 데스크톱 프로젝트입니다. VR180 SBS를 주 대상으로 하며 일반 2D 영상도 지원할 계획입니다.

## 현재 상태

Phase 5에서 선택한 영상의 정적 Contact Sheet, 장면 전환 WebP, 동영상 미리보기 WebP, 움직이는 Contact Sheet를 미리보고 저장할 수 있습니다. [FFmpeg 공유 DLL을 설치](docs/native-media.md)하면 로컬 영상 또는 Windows에서 접근 가능한 UNC 경로를 열어 원본과 보정 결과를 확인할 수 있습니다. 목록 썸네일과 메타데이터는 원본 크기와 수정 시간을 기준으로 SQLite에 캐시합니다. 작업 큐 일괄 실행은 Phase 6 범위입니다.

- 원본 SBS와 보정 결과를 같은 시점에서 비교하고, 재생 중이나 일시 정지 상태에서 FOV와 시점을 조절하는 것이 목표입니다.
- 정적 Contact Sheet, 장면 전환형 Animated WebP, 영상 구간형 Animated WebP, 움직이는 Contact Sheet를 개별 또는 복수로 생성합니다.
- Windows 네트워크 드라이브와 UNC 경로의 영상을 직접 읽고, 필요한 시점으로 탐색합니다. 원본 파일은 읽기 전용으로 다룹니다.
- 일괄 작업의 진행률과 오류를 확인하고, 출력 유형별 파일명과 저장 위치, 기존 파일 처리 정책을 설정합니다.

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

[요구사항](docs/requirements.md) · [아키텍처](docs/architecture.md) · [작업 지침](AGENTS.md)
