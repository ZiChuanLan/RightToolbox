# Third-party notices and engine policy

Original RightToolbox source is MIT. No source from File Converter, PowerToys or ShellAnything was copied.

- .NET/WPF: the initial build is framework-dependent and uses installed .NET 10. Preserve Microsoft notices when redistributing framework/apphost components. https://github.com/dotnet/runtime/blob/main/LICENSE.TXT
- Native bridge: MinGW-w64 runtime licenses and the GCC Runtime Library Exception apply to relevant compiler/runtime components in MinGW builds. Original application source remains MIT. https://www.mingw-w64.org/license/ ; https://www.gnu.org/licenses/gcc-exception-3.1.html
- FFmpeg: **not bundled or downloaded**. Licensing varies with build flags (LGPL/GPL/nonfree); audit the exact build before bundling. https://ffmpeg.org/legal.html
- MiniPdf (Apache-2.0): bundled as a NuGet dependency for Office→PDF; replacement for the previous LibreOffice requirement. https://github.com/mini-software/MiniPdf
- Media Foundation / Windows SDK projection: ships with Windows and the .NET SDK; no separate download and no bundled third-party binary.
- LibreOffice: **no longer required or referenced**; Office→PDF no longer shells out to any external suite.
- LocalSend: independent implementation of the documented v2 protocol, not copied application source. https://github.com/localsend/protocol

A source license is not permission to redistribute every engine. Packagers must preserve the notices for their chosen toolchain and bundled components.
