# VR Thumbnail Maker 요구사항

## 사용 환경과 작업 흐름

Windows x64에서 VR180 SBS 및 일반 2D 영상을 처리한다. 주요 검증 대상은 5K·8K HEVC, 10 GB 이상 파일 수백 개, 로컬 저장소와 SMB NAS 혼용, RTX 5060 Ti 환경이다. NVIDIA 가속을 우선 검토하고 다른 GPU 및 CPU 경로도 제공한다.

폴더 열기 → 대표 영상 선택 → 실시간 VR 보정 → 출력 설정과 미리보기 → 일괄 등록 → 실행과 모니터링 순으로 작업한다. 공통 창은 좌측 Media Library 및 Media Items, 중앙 VR Preview / Output Preview / Queue / Log, 우측 탭별 설정과 상세 정보로 구성한다. IDE 스타일의 조밀한 다크 테마를 기본으로 하며 라이트 테마도 지원한다. 패널 크기 조절과 접기, 마우스 및 키보드 작업을 지원한다.

## 라이브러리와 재생

- 로컬·외장 디스크, Windows 매핑 드라이브, UNC 및 SMB 공유를 Windows 파일 시스템 경로로 연다. 폴더 선택, 경로 직접 입력, 하위 폴더 포함, 검색·필터, 다중 선택, 개별·일괄 등록을 지원한다.
- 파일 목록을 가상화하고 먼저 표시한다. 해상도, 코덱, 재생시간, 크기 및 기존 출력 상태는 백그라운드에서 확인한다. 네트워크 경로와 연결 상태를 식별할 수 있게 표시한다.
- 원본과 보정 결과는 같은 시간 위치에서 비교하고 각각 확대할 수 있다. 재생, 일시 정지, 탐색, 정지 프레임 확인을 지원한다.
- Eye는 Auto / Left / Right / None, Projection은 Auto / Fisheye 180° / Equirectangular 180° / None이다. 두 설정은 독립적으로 적용한다. FOV·Yaw·Pitch·Roll과 초기화를 제공하며 드래그로 시점, 휠로 FOV를 조절한다. 재생 중과 정지 상태에서 설정을 즉시 반영한다.
- 공통, 폴더 및 영상별 설정과 사용자 프리셋을 지원한다. 현재 설정을 영상·폴더·전체 기본값에 적용한다. 미리보기에서 확인한 보정과 프레이밍을 출력에 사용한다.

## 출력과 미리보기

| 유형 | 출력 | 고유 설정 |
|---|---|---|
| A | 정적 Contact Sheet, 기본 JPEG | 행·열 |
| B | 정지 장면 전환형 Animated WebP | 장면별 표시 시간, 반복 |
| C | 짧은 구간 순차 재생형 Animated WebP | 구간 수·길이, FPS |
| D | 여러 셀이 동시에 재생되는 Animated WebP Contact Sheet | 행·열, 재생 시간, FPS |

유형별로 독립 선택하며 복수 출력을 지원한다. 중앙의 유형 탭은 미리볼 대상을 고른다. 유형에 맞춰 비율, 해상도, 셀 간격, 외부 여백, 배경, 타임스탬프 위치, 메타데이터, 글꼴 크기·색상, 품질을 설정한다. 그리드 배치는 즉시 반영하고 실제 프레임 및 애니메이션 미리보기는 비동기로 준비한다. 애니메이션 출력은 WebP를 사용한다.

## 저장 및 작업 관리

- Settings의 File Naming에서 A/B/C/D의 기본 패턴을 각각 `{filename}.jpg`, `{filename}.slideshow.webp`, `{filename}.preview.webp`, `{filename}.grid.webp`로 제공한다. 패턴·접미사 편집, 변수 삽입, 실시간 미리보기, 검증 및 기본값 복원을 지원한다.
- 변수는 `{filename}`, `{type}`, `{cols}`, `{rows}`, `{width}`, `{height}`, `{eye}`, `{fov}`, `{fps}`, `{date}`, `{ext}`를 지원한다. 파일명은 Windows 규칙과 출력 형식에 맞아야 한다.
- Settings의 Storage에서 동일 폴더, 지정 하위 폴더, 별도 로컬·네트워크 폴더를 선택한다. 별도 폴더에는 라이브러리 루트 기준 상대 구조 유지 옵션을 제공한다. Output Preview 및 Queue에서는 적용 경로를 확인한다.
- 기존 결과는 Skip / Overwrite / Rename / Ask 정책을 적용한다. Ask는 해당 출력만 확인 대기로 둔다. 잘못된 이름, 경로, 출력 간 목적지 중복과 원본 경로 덮어쓰기는 차단한다.
- 영상별 작업과 유형별 하위 작업에 진행률과 상태를 표시한다. 등록, 제거, 실행, 일시 정지, 취소, 실패 재시도, 동시 처리 및 네트워크 접근 한도, 전체 진행률, 작업 상세, 로그를 제공한다. 작업 등록 시 적용값을 스냅샷으로 저장하고 실패를 작업별로 격리한다.
- 설정 카테고리는 General, Video Processing, VR Defaults, Output Defaults, File Naming, Storage, Network, Cache다. 테마, 처리 백엔드, 기본값, 경로, 재시도 및 캐시 정책은 재시작 후에도 복원한다.
