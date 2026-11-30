# FFmpeg 네이티브 런타임과 GPU 검증

## Windows x64 설치

앱은 FFmpeg.AutoGen 7.1.1을 사용합니다. FFmpeg 7.1.x Windows x64 공유 빌드의 전체 DLL 세트를 앱 실행 폴더 아래의 `native\ffmpeg`에 두거나, 실행 전에 `VRTM_FFMPEG_DIR`에 빌드의 절대 `bin` 경로를 지정합니다. 서로 다른 빌드에서 꺼낸 DLL을 혼용하면 안 됩니다. 시작 시 `avutil-59.dll`, `swresample-5.dll`, `swscale-8.dll`, `avcodec-61.dll`, `avformat-61.dll`과 각 ABI를 검사합니다. 누락·로드·버전 오류는 WPF Log에 표시됩니다. 앱 영상 처리는 DLL의 Native API를 호출합니다.

```powershell
$env:VRTM_FFMPEG_DIR = 'C:\tools\ffmpeg-7.1-shared\bin'
dotnet run --project VRThumbnailMaker.App
```

검증에는 Gyan Windows x64 공유 빌드 `7.1.1-full_build-www.gyan.dev`를 사용했습니다. ZIP SHA-256은 `9F28727E8B472A04C1D2E520AAA425DCA82721B995139B35710091130EA6E699`이며 WinGet 매니페스트와 일치했습니다. 이 시험용 빌드의 라이선스는 GPLv3 이상입니다. 앱 배포판에는 DLL을 묶지 않았습니다. 배포용은 보안 수정이 반영된 7.1.x LGPL 공유 빌드를 우선 검토하며, 선택한 빌드에서 FFmpeg 기능·코덱·라이선스·의존 DLL·출처·고지·소스 제공을 다시 확인합니다. [WinGet 설치 매니페스트](https://github.com/microsoft/winget-pkgs/blob/master/manifests/g/Gyan/FFmpeg/Shared/7.1.1/Gyan.FFmpeg.Shared.installer.yaml) · [FFmpeg 배포 및 라이선스](https://www.ffmpeg.org/legal.html)

## 재사용할 처리 경로

- `VideoSession`은 입력 핸들, demux, 디코더, Seek 및 프레임 리소스를 세션별로 관리합니다. 컨테이너·스트림 태그, 회전 행렬, 색 정보, 오디오 채널, 구면·스테레오 사이드 데이터 코드를 읽습니다. VR 메타데이터가 없으면 화면 비율로 포맷을 판정하지 않습니다.
- `FrameReader`는 하드웨어 프레임 반환까지 검사하고 실패하면 다음 허용 백엔드를 시도합니다. DXGI의 어댑터 목록 및 LUID와 CUDA 장치를 연결합니다. Quick Sync는 선택한 D3D11VA 장치에서 파생 장치를 만드는 경로를 사용합니다.
- `D3D11VrRenderer`는 원본 텍스처를 유지하고 HLSL 상수만 바꿔 동일 프레임을 다시 보정합니다. 크기 변경 시 대상과 staging 텍스처를 재생성하며, 장치 유실은 오류와 함께 전달합니다.
- `WebpEncoder`는 FFmpeg의 libwebp로 정적 프레임을 인코딩하고 RIFF 애니메이션 컨테이너에 요청한 표시 시간과 반복 횟수로 기록합니다. 인코더 입력 및 프레임별 버퍼를 제한하고 결과를 호출자 스트림으로 순차 기록합니다. 저장하는 상위 호출자가 임시 파일과 최종 파일 반영을 관리합니다. [WebP RIFF 컨테이너](https://developers.google.com/speed/webp/docs/riff_container)

| 경로 | 디코딩 이후 데이터 전달 |
|---|---|
| A · NVDEC | CUDA의 NV12/P010 Y·UV 평면을 매핑된 D3D11 텍스처에 GPU 내 복사합니다. HLSL에서 YUV→RGB와 투영을 수행합니다. |
| B · D3D11VA | FFmpeg가 반환한 D3D11 텍스처 배열 슬라이스를 같은 장치의 비디오 프로세서에서 BGRA로 변환합니다. HLSL이 결과 텍스처를 샘플링합니다. |
| C · CPU | FFmpeg가 CPU에서 디코딩·색 변환한 BGRA 프레임을 D3D11에 업로드합니다. 같은 HLSL을 사용합니다. |

A와 B 모두 표시 크기의 최종 출력과 원본 보기용 결과를 WPF에 표시할 때 CPU로 읽어옵니다. 디코딩 원본 전체의 CPU 다운로드는 GPU 전달 경로에 포함되지 않습니다. CUDA 등록, GPU 표면 형식 또는 색 처리 제약에 걸리면 로그를 남기고 FFmpeg의 BGRA 전달 경로로 전환합니다. PQ/HLG의 HDR→SDR 톤 매핑은 지원 범위에 포함하지 않았습니다. [NVIDIA CUDA–D3D11 상호 운용](https://docs.nvidia.com/cuda/cuda-driver-api/group__CUDA__D3D11.html)

### WPF 표시

이번 단계의 단일 프레임 확인은 GPU에서 작게 그린 뒤 WPF `BitmapSource`로 표시합니다. 원본 보기는 최대 1280×720이고 보정 보기는 960×540입니다. 그리기 결과만 읽어오므로 기존 WPF 오버레이, 분할 패널 및 DPI 동작을 유지합니다.

격리 검증 창에서 `D3DImage`가 D3D9Ex를 통해 D3D11의 공유 BGRA 표면을 열고 128×128 프런트 버퍼를 받는 것을 확인했습니다. `HwndHost`는 자식 HWND에 만든 D3D11 플립 스왑 체인에서 `Present`에 성공했습니다. D3DImage는 WPF 합성과 호환되며 D3D9Ex 장치, 어댑터 일치, 프런트 버퍼의 가용성 복구가 필요합니다. HwndHost는 D3D11에서 직접 표시할 수 있으나 자식 HWND 위에 WPF 요소를 겹칠 때 Airspace 제약이 있습니다. 연속 재생에서는 기존 오버레이를 유지하기 위해 D3DImage를 우선 검토합니다. 장시간 재생과 모니터 이동, 장치 복구를 검증한 뒤 표시 방식을 확정합니다. [WPF와 Direct3D9 연동](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/wpf-and-direct3d9-interoperation) · [WPF Airspace](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/technology-regions-overview)

### 투영 규약

- 카메라의 +X는 오른쪽, +Y는 위, +Z는 정면입니다. FOV는 도 단위의 수평 각도이며, 세로 각은 출력 폭과 높이의 비로 파생합니다.
- 양의 Yaw는 오른쪽, 양의 Pitch는 위를 향합니다. Roll은 +Z 축 기준으로 XY 광선을 +X에서 +Y 방향으로 회전합니다. 광선에 Roll, Pitch, Yaw 순서로 적용합니다.
- Equirectangular 180°는 경도와 위도를 각각 정면 기준 ±90°로 샘플링하며 뒤쪽 광선은 검게 표시합니다. Fisheye 180°는 단안 이미지 중앙에 지름이 맞는 원을 가정하는 등거리 모델입니다. 렌즈 보정·중심 이동·다른 어안 투영은 별도 보정이 필요합니다.
- SBS는 열 경계에서 좌우를 분리하고 샘플이 반대쪽 눈으로 번지지 않게 제한합니다. 투영을 끄면 선택한 영역을 원래 비율로 맞춥니다. 눈 분리와 투영은 별개입니다.

## 네트워크 입력과 취소

`FileInput`은 Windows 파일 시스템을 통해 로컬·매핑 드라이브·UNC 파일을 읽기 전용으로 엽니다. FFmpeg는 커스텀 AVIO 버퍼와 64비트 오프셋을 통해 원본에 Seek합니다. 열기와 읽기는 UI 바깥에서 수행합니다. 취소는 FFmpeg interrupt와 비동기 파일 읽기에 전달합니다. Windows의 SMB 파일 핸들 열기와 일부 드라이버 작업은 즉시 중단되지 않을 수 있습니다. 분석 단계는 8 MiB 프로브와 3초 분석 범위를 사용하나 읽기량은 컨테이너 인덱스와 GOP 구조에 따라 달라집니다. AVIO 카운터는 FFmpeg에 전달한 바이트를 나타내며 실제 SMB 전송량과 OS 캐시 적중을 구분하지 않습니다.

## 실측 결과

RTX 5060 Ti, NVIDIA 드라이버 621.24에서 같은 합성 영상과 시간 위치 다섯 개를 사용했습니다. 아래 값은 세션 준비와 첫 프레임 이후의 `Seek → 디코딩 → HLSL → 640×320 CPU readback` 평균이며 단위는 ms입니다.

| 로컬 샘플 | CPU 업로드 | NVDEC GPU 전달 | D3D11VA GPU 전달 |
|---|---:|---:|---:|
| H.264 8비트, 640×320 | 6.5 | 14.1 | 9.4 |
| HEVC 10비트, 640×320 | 8.1 | 1.9 | 2.1 |
| AV1 10비트, 640×320 | 8.3 | 2.8 | 2.2 |
| HEVC 10비트, 7680×3840 | 222.4 | 16.3 | 16.7 |

8K 샘플의 열기·분석 및 디코더 초기화는 CPU 1.8 ms, NVDEC 42.8 ms, D3D11VA 108.0 ms였습니다. 640×360 HLSL 보정·readback 20회 평균은 0.53 ms였습니다. 이 입력들은 1~4초 합성 영상이므로 연속 재생, 대용량 NAS 및 장시간 배치 성능을 대표하지 않습니다.

10 GiB 오프셋에 컨테이너 메타데이터를 둔 로컬 희소 MP4에서 파일 열기와 1.417초 프레임 추출까지 AVIO가 265,974바이트를 읽었습니다. 별도로 Edge 디코더는 Animated WebP의 두 프레임, 125 ms와 375 ms 표시 시간 및 반복을 확인했습니다. 실제 NAS, AMD 및 Intel 하드웨어, 장시간 VRAM 안정성은 추가 검증이 필요합니다.

## 재현

`VRTM_TEST_FIXTURES`를 실행 가능한 테스트 영상 폴더로 지정하면 [NativeMediaIntegrationTests](../VRThumbnailMaker.Tests/NativeMediaIntegrationTests.cs)가 켜집니다. 파일 이름과 설정은 아래와 같습니다. 시험용 영상 생성에만 `ffmpeg.exe`를 사용합니다. 이 명령은 현재 폴더에 테스트 파일을 새로 생성하므로 별도의 테스트 폴더에서 실행합니다.

```powershell
& $ffmpeg -f lavfi -i 'testsrc2=duration=4:size=640x320:rate=30' -f lavfi -i 'sine=frequency=440:duration=4' -c:v libx264 -g 30 -pix_fmt yuv420p -c:a aac -movflags +faststart '검증 영상 & SBS #1.mp4'
& $ffmpeg -f lavfi -i 'testsrc2=duration=2:size=640x320:rate=24' -c:v libx265 -x265-params 'log-level=error:keyint=24:pools=4' -pix_fmt yuv420p10le 'hevc10.mp4'
& $ffmpeg -f lavfi -i 'testsrc2=duration=2:size=640x320:rate=24' -c:v libaom-av1 -cpu-used 8 -g 24 -pix_fmt yuv420p10le 'av1-10.mp4'
& $ffmpeg -f lavfi -i 'testsrc2=duration=1:size=7680x3840:rate=4' -c:v libx265 -preset ultrafast -crf 30 -x265-params 'log-level=error:keyint=4:pools=6' -pix_fmt yuv420p10le 'hevc-8k-10.mp4'
```

저장소 루트에서 다음과 같이 실행합니다. NAS 파일을 준비한 경우에만 `VRTM_TEST_NAS_VIDEO`를 지정합니다.

```powershell
$env:VRTM_FFMPEG_DIR = 'C:\tools\ffmpeg-7.1-shared\bin'
$env:VRTM_TEST_FIXTURES = 'C:\media-test'
# $env:VRTM_TEST_NAS_VIDEO = '\\NAS\Share\large-test-video.mp4'
dotnet test VRThumbnailMaker.sln --logger 'console;verbosity=detailed'
```
