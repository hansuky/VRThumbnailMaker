# 타사 구성요소 고지 및 배포 검토

로컬 후보 ZIP은 앱과 런타임 의존성을 담습니다. FFmpeg, libwebp 및 로컬 영상 검증 데이터는 별도로 준비합니다.

| 구성요소 | 출처와 라이선스 |
|---|---|
| CommunityToolkit.Mvvm | [.NET Community Toolkit · MIT](https://github.com/CommunityToolkit/dotnet/blob/main/License.md) |
| FFmpeg.AutoGen | [FFmpeg.AutoGen · MIT](https://github.com/Ruslan-B/FFmpeg.AutoGen) |
| Microsoft.Data.Sqlite.Core | [EF Core · MIT](https://github.com/dotnet/efcore/blob/main/LICENSE.txt) |
| Vortice.Windows, SharpGen Runtime | [Vortice · MIT](https://github.com/amerkoleci/Vortice.Windows/blob/main/LICENSE) · [SharpGenTools](https://github.com/SharpGenTools/SharpGenTools) |
| SQLitePCLRaw 및 SQLite | [SQLitePCLRaw · Apache-2.0](https://github.com/ericsink/SQLitePCL.raw) · [SourceGear.sqlite3 Windows 바이너리](https://www.nuget.org/packages/SourceGear.sqlite3/3.50.4.2) · [SQLite 소스 퍼블릭 도메인](https://sqlite.org/copyright.html) |
| .NET 및 WPF | [.NET Runtime](https://github.com/dotnet/runtime) · [WPF](https://github.com/dotnet/wpf) |

빌드 스크립트는 복원된 NuGet 패키지에 들어 있는 라이선스 원문과 고지를 `licenses/`에 복사합니다. FFmpeg의 로컬 검증에는 Gyan 7.1.1 full shared 빌드를 사용했으며, 해당 빌드는 GPLv3 이상을 표시합니다. FFmpeg를 포함하는 공개 패키지에는 최종 공유 빌드의 구성 옵션, 라이브러리별 원문 고지, 해당 바이너리와 정확히 대응하는 소스 및 빌드 정보가 필요합니다. libwebp는 FFmpeg 빌드에 따라 포함 방식이 달라집니다. 공개 릴리스 전에는 패키지에 라이선스 원문이 없거나 조건 표시가 불충분한 전이 의존성도 별도로 확인합니다. [FFmpeg 배포 지침](https://ffmpeg.org/legal.html) · [libwebp 라이선스](https://chromium.googlesource.com/webm/libwebp/+/refs/heads/main/COPYING)
