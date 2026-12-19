FModel - An Unreal Engine Archives Explorer in C#
------------------------------------------

[![CI Status](https://img.shields.io/github/actions/workflow/status/4sval/FModel/qa.yml?label=CI)](https://github.com/4sval/FModel/actions)
[![Latest](https://img.shields.io/github/v/release/4sval/FModel?color=yellow)](https://fmodel.app/download)
[![Donate](https://img.shields.io/badge/sponsor-DB61A2?logo=GitHub-Sponsors&logoColor=white)](https://fmodel.app/donate)
[![Discord](https://discord.com/api/guilds/637265123144237061/widget.png?style=shield)](https://fmodel.app/discord)
***

### Description:
FModel is an archive explorer for [Unreal Engine](https://www.unrealengine.com/en-US/) games that uses [CUE4Parse](https://github.com/FabianFG/CUE4Parse) as its core parsing library, providing robust support for the latest UE4 and UE5 archive formats. It aims to deliver a modern and intuitive user interface, powerful features, and a comprehensive set of tools for previewing and converting game packages, empowering YOU to understand games' inner workings with ease.

FModel is actively maintained and developed by a dedicated community of contributors, and welcomes all new contributions and feedback.

### About this fork:
This fork adds a native-Linux, headless exporter (`fmcli`, in `FModel.Cli/`) and Wine helpers for the GUI (`linux/`).
It is built on [CUE4Parse](https://github.com/FabianFG/CUE4Parse) and follows FModel's reader settings.

- `fmcli <game> info|ls|json|export|raw|loc|audio ...`: see the usage comment at the top of `FModel.Cli/Program.cs`.
- Copy `FModel.Cli/games.example.json` to `FModel.Cli/games.json` and fill in your own game folder, AES key and UE version. `games.json` is git-ignored, so keys stay local.
- Build: `dotnet build FModel.Cli -c Release` (needs the .NET 10 SDK and `git submodule update --init`).
- `linux/build-wine.sh` and `linux/fmodel-wine.sh` build and run the GUI under Wine.
- `linux/ue-sequencer-camera.py` and `linux/transcribe-voices.py` post-process fmcli exports.
- The CUE4Parse submodule is a fork with an ACL 1.x decoder, CRI cue enumeration and a Linux export-path fix.

This fork has no affiliation with the FModel authors, and contains no game data or keys.

### Installation:
For installation, follow the instructions from [here](https://github.com/4sval/FModel/wiki/Installing-FModel)

### Sponsorship:
<p>
  <a href="https://1password.com/">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://cdn.fmodel.app/i/svg/1password-light.svg">
      <source media="(prefers-color-scheme: light)" srcset="https://cdn.fmodel.app/i/svg/1password-dark.svg">
      <img src="https://cdn.fmodel.app/i/svg/1password-light.svg" width="256px">
    </picture>
  </a>
</p>

### License:
FModel is licensed under [GPL-3](https://github.com/4sval/FModel/blob/dev/LICENSE), and licenses of third-party libraries used are listed [here](https://github.com/4sval/FModel/blob/dev/NOTICE).