# ADR 0002: .NET 10 with a Windows target framework

- Status: Accepted
- Date: 2026-12-06

## Context
The SRS asks for a Windows background worker. It also needs OCR without paid APIs. The machine has the .NET 10 SDK (10.0.404) and runtime 10.0.15.

## Decision
- Mindora.Core targets `net10.0`.
- Infrastructure, App and Tests target `net10.0-windows10.0.19041.0`, so they can call `Windows.Media.Ocr` (WinRT).
- The release is framework-dependent and needs the ASP.NET Core 10 runtime.

## Consequences
- The app runs on Windows 10 2004+ and Windows 11 only. This matches the scope ("personal Windows PC").
- The core logic stays portable.
- `install.ps1` checks that the runtime is present.
