# Third-party notices and engine policy

Original RightToolbox source is MIT. No source from File Converter, PowerToys or ShellAnything was copied.

- .NET/WPF: the initial build is framework-dependent and uses installed .NET 10. Preserve Microsoft notices when redistributing framework/apphost components. https://github.com/dotnet/runtime/blob/main/LICENSE.TXT
- Native bridge: MinGW-w64 runtime licenses and the GCC Runtime Library Exception apply to relevant compiler/runtime components in MinGW builds. Original application source remains MIT. https://www.mingw-w64.org/license/ ; https://www.gnu.org/licenses/gcc-exception-3.1.html
- FFmpeg: **not bundled or downloaded**. Licensing varies with build flags (LGPL/GPL/nonfree); audit the exact build before bundling. https://ffmpeg.org/legal.html
- LibreOffice: **not bundled or downloaded**. Any redistributed installer/binary follows its own licenses. https://www.libreoffice.org/about-us/licenses/
- LocalSend: independent implementation of the documented v2 protocol, not copied application source. https://github.com/localsend/protocol

A source license is not permission to redistribute every engine. Packagers must preserve the notices for their chosen toolchain and bundled components.
