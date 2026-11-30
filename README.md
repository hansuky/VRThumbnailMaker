# VR Thumbnail Maker

로컬 드라이브와 SMB NAS에 저장된 대용량 VR 영상에서 썸네일과 애니메이션 미리보기를 만드는 Windows 데스크톱 프로젝트입니다. VR180 SBS를 주 대상으로 하며 일반 2D 영상도 지원할 계획입니다.

## 현재 상태

Phase 2에서 Media Library, VR Preview, Output Preview, Queue, Log 및 Settings의 WPF 기반을 구현했습니다. 로컬·UNC 폴더 탐색, 보정값 입력, 출력 그리드와 파일명 미리보기, 큐 등록을 확인할 수 있습니다. 영상 재생, 코덱 메타데이터, GPU 보정 및 일괄 생성은 후속 단계의 구현 범위입니다.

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

Phase 1에서는 솔루션 빌드와 SQLite x64 메모리 연결 테스트를 검증했습니다. FFmpeg·libwebp 네이티브 배포와 GPU·NAS 영상 처리는 후속 검증 항목입니다.

## 프로젝트 구성

| 프로젝트 | 담당 영역 |
|---|---|
| App | WPF 화면과 MVVM |
| Core | 공통 모델, 계약, 작업 및 파일명 정책 |
| Media | FFmpeg 디코딩, VR 보정, Direct3D 11 렌더링, 출력 인코딩 |
| Infrastructure | 파일 시스템, 하드웨어 감지, JSON 설정, SQLite 캐시 |
| Tests | 단위 및 통합 테스트 |

[요구사항](docs/requirements.md) · [아키텍처](docs/architecture.md) · [작업 지침](AGENTS.md)
