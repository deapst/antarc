# Antarc

A fast, minimal browser for Windows. C# (WPF) with Microsoft Edge WebView2, the same Chromium engine as Edge.

To install it, download `AntarcSetup.exe` from the Releases page and open it. It needs 64-bit Windows 10 or 11. It isn't signed, so Windows may warn you: choose **More info**, then **Run anyway**.

- `app/Antarc.exe` is the finished browser, once you have built it. Keep the files in `app` together.
- `AntarcSetup.exe` is the installer to give to other people. It has .NET packed inside, so they need nothing else.
- `src` is the source code, `tests` checks the logic, and `installer` builds the installer.

The copy in `app` needs the .NET 9 Desktop Runtime (or newer) and the WebView2 Runtime, which comes with Windows 11.

## Your files

Everything is stored in `%LOCALAPPDATA%\Antarc`. The browser used to be called Sliver; the first start moves an old `%LOCALAPPDATA%\Sliver` folder over (`src/OldName.cs`).

| File | What it holds |
|---|---|
| `shortcuts.json` | Every keyboard shortcut. Changes work as soon as you save. |
| `settings.json` | What you choose in Settings (`Ctrl+,`), plus `search`, the search engine's address with `%s` for the words. Edit it while Antarc is closed. |
| `history.json` | History |
| `bookmarks.json` | Bookmarks. They are off until you turn them on in Settings; turning them off again keeps this file. |
| `tabs.json` | The tabs open now, so they survive a crash. Closing Antarc deletes it unless Settings says to reopen tabs. Private windows are never in it. |
| `update` | A downloaded installer that hasn't run yet |
| `ublock` | The copy of uBlock Origin Lite in use |
| `engine` | Cookies, cache, site data and saved passwords (encrypted by the engine for your Windows account) |
| `log.txt` | Errors, if there were any |

## Ad blocking

Normal windows run [uBlock Origin Lite](https://github.com/uBlockOrigin/uBOL-home), unmodified and under its own licence (GPL v3). One version comes with Antarc in `src/ublock`. Once a day Antarc asks GitHub for a newer one, checks the download against the fingerprint published there, and uses it from the next start.

The web engine doesn't run extensions in private windows, so there Antarc checks each request against uBlock's lists itself (`BlockRules` in `src/Blocker.cs`). That stops the requests but doesn't hide empty ad boxes.

## Updates

Once a day Antarc asks GitHub whether this project has a newer release (`src/Updater.cs`). If so, a button appears next to the menu. It downloads `AntarcSetup.exe` when you click it, checks it against the fingerprint GitHub publishes, and runs it with `/update` once you choose to restart. Antarc then opens again with the same tabs.

To publish a version: raise `<Version>` in `src/Antarc.csproj`, build the installer, and make a release tagged `v` plus that version, with `AntarcSetup.exe` attached under exactly that name.

## Address bar

| Type | To get |
|---|---|
| words | Google search |
| an address | that site |
| `^` then a space | history |
| `%` then a space | open tabs |
| `*` then a space | bookmarks, if they are on |
| `?` first | a search, even if it looks like an address |

## Liquid glass

Antarc has one look: see-through glass that shows whatever is behind the window, with white (or near-black on light glass) for the open tab and whatever is switched on. Settings has its shade, tint, blur, clearness, edge shine and roundness. Seeing through the window needs Windows 11 and **Transparency effects** turned on in Windows; without them the glass is solid. The colours are in `src/Themes.cs`; the tests check that text stays readable.

## Default browser

`src/DefaultBrowser.cs` lists Antarc with Windows as a browser, under `HKEY_CURRENT_USER`. The installer, `install.ps1` and the button in Settings all use it, and uninstalling undoes it. Windows doesn't let an app make itself the default, so the button opens Windows' own page for that.

## Build

    dotnet publish src -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o app
    dotnet run --project tests -c Release
    powershell -ExecutionPolicy Bypass -File installer\build.ps1

The last one makes a new `AntarcSetup.exe`. Running it on a PC that already has Antarc updates it.

## Licence

Antarc is under the [MIT licence](LICENSE). The copy of uBlock Origin Lite in `src/ublock` is not part of that: it is by Raymond Hill, unmodified, under the GPL v3. The installer also contains Microsoft's .NET and WebView2 files, under their own licences.
