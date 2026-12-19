#!/usr/bin/env bash
# Launch the Wine build of FModel (made by linux/build-wine.sh) in its own prefix.
# mscoree must stay enabled: Wine's built-in mscoree is what loads .NET's IL-only DLLs.
# In the prefix, map a drive letter to your game library (winecfg -> Drives) so FModel can open the Paks.
export WINEPREFIX=${WINEPREFIX:-$HOME/.wine-fmodel}
export WINEDLLOVERRIDES=${WINEDLLOVERRIDES:-mshtml=}
export WINEDEBUG=${WINEDEBUG:--all}
cd "${FMODEL_WINE_DIR:-$HOME/FModel-wine}" && exec wine FModel.exe "$@"
