#!/usr/bin/env bash
# Launch the Wine build of FModel (made by linux/build-wine.sh) in its own prefix.
# mscoree must stay enabled: Wine's built-in mscoree is what loads .NET's IL-only DLLs.
# In the prefix, G: is /mnt/AllForMe (the Steam libraries) and E: is /mnt/OneForAll.
export WINEPREFIX=${WINEPREFIX:-/mnt/OneForAll/wine/fmodel}
export WINEDLLOVERRIDES=${WINEDLLOVERRIDES:-mshtml=}
export WINEDEBUG=${WINEDEBUG:--all}
cd "${FMODEL_WINE_DIR:-/mnt/OneForAll/FModel-wine}" && exec wine FModel.exe "$@"
