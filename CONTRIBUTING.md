# Contributing

## Set up

You need Windows x64 and the .NET 10 SDK.

```
dotnet build POE2Overlay.slnx
dotnet test tests/POE2Overlay.Tests
```

On Linux or WSL, add `-p:EnableWindowsTargeting=true` to build and test. Running it needs Windows and the game:

```
src\POE2Overlay.App\bin\Debug\net10.0-windows\POE2Overlay.exe --console
```

## Where things are

| Folder | What it holds |
| --- | --- |
| `src/POE2Overlay.Core` | Reads the game's memory. Every offset is in `Game/Poe2Offsets.cs`. |
| `src/POE2Overlay.App` | The program: overlay, control panel and local web API (`localhost:7777`). |
| `src/POE2Overlay.Research` | Tools that find the offsets again after a game patch. Never shipped. |
| `tests/POE2Overlay.Tests` | Tests that run without the game. |
| `tools` | Scripts that rebuild the game data and icons after a patch. |

[CLAUDE.md](CLAUDE.md) describes the architecture in detail.

## Rules

- **Stay outside the game.** Never inject into it or hook it. Never send it a key, a click or a window message: the automatic life flask and mana flask, off by default, are the only exceptions.
- A wrong or missing marker gets a test.

## Changes

1. Branch from `main`.
2. Add a line to the [changelog](CHANGELOG.md) if users will notice the change.
3. Open a pull request. CI has to pass before it is merged.

## Releases

1. Set `<Version>` in `src/POE2Overlay.App/POE2Overlay.App.csproj`, give that version a section in the changelog, and merge it.
2. Push a matching `vX.Y.Z` tag.

The tag builds and publishes the release, with its changelog section as the notes. It stops if the tag, the version and the changelog don't match.
