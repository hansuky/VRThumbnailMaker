# VR Thumbnail Maker 아키텍처

## 솔루션 구성

Visual Studio 2022용 `.sln`과 SDK 스타일 C# 프로젝트를 사용한다. App은 `net8.0-windows` WPF를, 나머지는 `net8.0`을 대상으로 한다. 공통 빌드 속성으로 x64를 지정한다.

| 프로젝트 | 책임 | 직접 참조 |
|---|---|---|
| App | WPF 뷰, ViewModel, 화면 상태와 조합 | Core, Media, Infrastructure |
| Core | 모델, 계약, 작업과 파일명 정책 | 없음 |
| Media | FFmpeg 디코딩·탐색·재생, VR 보정, D3D11/HLSL 렌더링, 출력 인코딩 | Core |
| Infrastructure | 파일 시스템, DXGI 하드웨어 탐지, JSON 설정, SQLite 캐시, 로그 | Core |
| Tests | 단위 및 통합 테스트, 미디어·경로 검증 | Core, Media, Infrastructure |

패키지는 참조 프로젝트별로 고정한다. Vortice.Windows 제품군은 필요한 Direct3D11과 DXGI 패키지를 참조한다. JSON에는 .NET의 System.Text.Json을 사용한다.

## 미디어 경로

FFmpeg.AutoGen에서 공통 demux, 디코딩, 시간 기준 탐색, 프레임과 구간 추출을 제공한다. 플레이어와 배치 작업은 디코더 계약을 공유하며 세션, 취소와 네이티브 리소스는 각자 관리한다. VR 보정은 SBS 분리, 좌표계, 투영, 카메라 각도, 출력 비율과 리사이즈를 공통 모델로 정의한다. 보정 변경 시 현재 디코딩 프레임을 재사용한다. CPU와 HLSL 경로는 동일 입력으로 결과를 비교한다.

DXGI 어댑터 정보와 FFmpeg 디코더·장치·코덱 지원을 함께 확인한다. 자동 가속 우선순위는 NVIDIA NVDEC → D3D11VA → CPU, AMD D3D11VA → CPU, Intel Quick Sync → D3D11VA → CPU다. 기타 환경은 사용 가능한 가속을 검사한 뒤 CPU 경로를 사용한다. NVDEC에서 D3D11로 전달할 때 복사 비용을 측정하고 정책 변경이 필요하면 검토를 요청한다. 실제 사용 중인 백엔드와 측정 가능한 CPU·GPU·VRAM·Video Decode·네트워크 통계만 표시한다.

Animated WebP는 libwebp로 인코딩한다. 네 가지 출력의 샘플링 계획이 겹치면 동일 프레임·구간을 재사용하고 작업 단위로 메모리 사용을 제한한다. 작업은 목적지 폴더의 전용 임시 파일에 쓰고 완료한 뒤 최종 파일로 반영한다. 실패나 취소 시 해당 임시 파일을 정리한다.

## 네트워크와 설정

UNC와 매핑 드라이브는 Windows 파일 시스템에서 읽는다. FFmpeg 탐색은 필요한 구간에 접근하며, 컨테이너 인덱스와 키프레임 배치에 따라 탐색에 수반되는 읽기량이 달라질 수 있다. 영상 전체의 로컬 복사를 사용하지 않는다. 제한된 SQLite 캐시는 메타데이터, 목록용 썸네일, 처리된 프레임만 다루며 원본 변경 시 해당 항목을 무효화한다.

파일 조회, 메타데이터, 재생 준비, 출력은 UI 스레드 밖에서 수행한다. 네트워크 접근과 GPU 작업의 동시성을 제한하고, 시간 초과와 일시적 연결 실패는 재시도 가능 상태로 표시한다. 접근 거부는 경로와 단계가 포함된 오류로 표시한다. 설정은 로컬 JSON에 저장하며 큐 등록 시 보정·출력·저장 정책을 캡처한다.

최종 출력 경로를 등록 전과 기록 직전에 검증한다. 같은 목적지에 대한 동시 작업을 제어하고 원본 경로 보호에는 대소문자 차이, UNC·매핑 별칭, 가능한 파일 동일성 확인을 고려한다. 경로가 원본과 같은지 안전하게 판단할 수 없는 경우 교체를 차단한다.

## 네이티브 배포와 검증

Phase 1은 솔루션의 패키지 복원과 빌드, SQLite x64 메모리 데이터베이스 연결을 검증했다. Phase 3은 FFmpeg 7.1.x 공유 DLL 로딩, 영상 탐색, RTX 5060 Ti 하드웨어 디코딩, GPU 프레임 전달과 HLSL, libwebp 인코딩을 연결했다. 설치 방법, 투영 좌표계, WPF 표시 경로, 로컬·UNC 테스트 재현은 [네이티브 미디어 검증](native-media.md)에 기록한다. SQLite는 Microsoft.Data.Sqlite.Core와 명시적으로 참조한 SQLitePCLRaw 번들을 사용한다.

FFmpeg의 라이선스는 빌드 옵션 및 포함 라이브러리에 따라 달라진다. 배포 후보의 구성 플래그와 구성요소별 라이선스를 확인하고, LGPL 동적 링크 빌드를 우선 검토한다. FFmpeg와 libwebp 배포 버전, 출처, 고지, 소스 제공 방식은 네이티브 검증 결과를 바탕으로 확정한다.

- [FFmpeg.AutoGen 바인딩과 버전](https://github.com/Ruslan-B/FFmpeg.AutoGen)
- [FFmpeg 배포 및 라이선스](https://www.ffmpeg.org/legal.html)
- [libwebp 라이선스](https://chromium.googlesource.com/webm/libwebp/+/refs/heads/main/COPYING)

Phase 2는 작업 공간을 구축한다. Phase 3 이후 라이브러리·플레이어, 네 가지 출력, 작업 큐 및 설정을 순서대로 구현하고, 마지막으로 대용량 NAS와 실제 장비 성능, 프레이밍 일치, 배포를 검증한다.
