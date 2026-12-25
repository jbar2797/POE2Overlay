# Contributing

## Set up

You need Windows x64 and the .NET 10 SDK.

```
dotnet build POE2Radar.slnx
dotnet test tests/POE2Radar.Tests
```

On Linux or WSL, add `-p:EnableWindowsTargeting=true` to build and test. Running the radar needs Windows and the game.

## Rules

- **Read-only.** Never inject into the game, hook it, or send it a key, a click or a window message.
- Offsets live in `src/POE2Radar.Core/Game/Poe2Offsets.cs`. Tools that look for them go in `src/POE2Radar.Research`.
- A wrong or missing marker gets a test.

[CLAUDE.md](CLAUDE.md) describes the architecture.

## Changes

1. Branch from `main`.
2. Add a line under *Unreleased* in the [changelog](CHANGELOG.md) if users will notice the change.
3. Open a pull request. CI has to pass before it is merged.

## Releases

Set `<Version>` in `src/POE2Radar.Overlay/POE2Radar.Overlay.csproj`, merge it, then push a matching `vX.Y.Z` tag. The tag builds and publishes the release.
