# Contributing

Use .NET 10 and a Windows x64 C++ toolchain. Run scripts/build.ps1 then scripts/test.ps1. Tests use only SDK/platform frameworks, not external test packages.

A new plugin normally belongs in a separate package using the documented v1 JSON Lines protocol. Engines remain optional and replaceable; do not add automatic downloads, privileged services or Explorer-loaded managed code for one tool.

Keep fixtures in dedicated test directories, restore only registry entries the test created, and preserve JUnit/log evidence. Review exact licenses before bundling engines. Source contributions use MIT; no CLA or hosted registry is required.
