# RightToolbox

<!-- impeccable:product-schema 1 -->

## Platform
Windows native desktop. Core and the JSON protocol are OS-neutral; other OS shell integrations are explicitly future work.

## Stack
Delegated by the user (「你看着办」「按你的计划」). .NET 10 WPF host, platform-neutral .NET core, a minimal native C++ shell bridge, and separate plugin processes. These toolchains are already installed on the development machine.

## Users
Confirmed job: act on selected files from an Explorer right-click toolbox. Audience hypothesis: everyday Windows users and developers extending their own tools; no enterprise policy or commercial requirements have been supplied.

## Product Purpose
One discoverable toolbox entry for contextual file operations. Support file occupancy inspection, conversion, image/video compression, batch rename and transfer through replaceable plugins.

## Capabilities and Constraints
User explicitly requires open source and general-purpose extensibility. Source, plugin protocol, schemas and a runnable example must be public-ready. Prefer local processing, no mandatory account, cloud backend, admin service or telemetry. Windows-first is the approved initial scope, not a cross-platform claim.

## Brand Commitments
RightToolbox is a provisional project name chosen for this iteration. The WPS reference describes the entry pattern and functionality, not a mandate to clone its brand or appearance.

## Product Principles
- A file selection is passed as a complete array, never one process per selected file.
- The host derives menus and parameter forms from manifests, not a fixed list of tools.
- Keep plugins and expensive processing outside Explorer.
- Preview destructive operations, retain originals on conversions, and make failure observable.
- MIT for original code; keep third-party engines optional and their licenses separate.

## Evidence on Hand
The development machine runs Windows 11 x64, .NET SDK 10.0.402 and MinGW g++ 16.2. No performance claims, production users or distribution/signing credentials have been supplied.
