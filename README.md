# MotionLockscreen

A UWP app that replaces the Windows 11 lock screen with a reconstruction of the
Windows Andromeda (OEMSK) concept lock screen.

(Build 26100+)

## How to switch 
Recommend using the following project

https://github.com/HelloWRC/LockScreenSwitcher

## Cautious!!!!
After setting it as the default lockscreen app. DO NOT OPEN IT ON THE DESKTOP!!!


Otherwise it will start in the background and froze the lockscreen.If you do this,open taskmgr and end its process.
It is safe to open it on the desktop without setting it as the default lockscreen app.

## If the lockscreen frozes for unknown reason,press Ctrl+Alt+Del to escape. 

### Desktop
![](https://github.com/Liiziip/Andromeda-Lockscreen-Rebuilt/blob/main/sample/10.0.26100.2-2026-12-03-13-29-21.png)
### Lockscreen
![](https://github.com/Liiziip/Andromeda-Lockscreen-Rebuilt/blob/main/sample/10.0.26100.2-2026-12-03-13-30-03.png)

## Features

| Feature | Notes |
|---|---|
| Animated wallpaper | Sky gradient / 178 stars / moon / treeline, four composited layers (extracted from `default.tattoo`) |
| Moon orbit | Follows the time of day on a circular arc: 00:00 far right, 12:00 centred, 24:00 far left |
| Star twinkle | Each star has its own 14–42 s cycle with a random phase |
| Brightness | Sky luminance follows a cosine gamma rule over the day; noon equals the source image |
| Clock & date | Large right-aligned digits, honours the system 12/24-hour setting; date block left-aligned |
| Status icons | SIM / network (offline, Ethernet, Wi-Fi) / battery (0–10 steps), all read from real system state |
| Ink | Pen only. Tip draws, tail erases; the trash button on the left clears the ink and leaves ink mode |
| Swipe to unlock | Drag follows the finger, spring-back on release, unlock at 35 % of the screen height; the hint leaves the top with a parallax offset |

## How it works

Two pieces are required, and both of them:

1. The manifest declares the lock screen extension
   ```xml
   <uap:Extension Category="windows.lockScreen" />
   ```
2. The registry points the lock screen provider at this app
   ```powershell
   Set-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Lock Screen" `
     -Name LockAppAumId -Value "<PackageFamilyName>!App"
   ```

The app must also handle `ActivationKind.LockScreen` in `OnActivated`, otherwise the
page never renders.

## Build

Requires **VS2026 MSBuild 17.14+** (`dotnet build` does not work), the **.NET 9 SDK**
and the **Windows SDK 10.0.26100**.

```powershell
msbuild MotionLockscreen.csproj /t:Rebuild /restore /p:Configuration=Release /p:Platform=x64
```

Supported platforms are `x64` and `ARM64`; output lands in
`bin\<Platform>\Release\net9.0-windows10.0.26100.0\win-<arch>\`.

Key project properties: `UseUwp`, `UseUwpTools`, `EnableMsixTooling`, `SelfContained`.

## Deploy

```powershell
cd bin\x64\Release\net9.0-windows10.0.26100.0\win-x64
Add-AppxPackage -Register .\AppxManifest.xml
```

Then point the registry value above at the app and press `Win + L`.

## Layout

```
MotionLockscreen.csproj / .sln
App.xaml(.cs)              activation routing
MainPage.xaml(.cs)         UI and all logic
Package.appxmanifest       manifest + lock screen extension
Assets\Scene\              sky / star / moon / tree + stars.csv
Assets\Status\             status icons + trash button
Assets\                    app logos and splash screen
```

## Known limitations

- Depends on an **undocumented** lock screen replacement mechanism. Microsoft states
  explicitly that third-party lock screens are not supported, so a Windows update may
  break this at any time.
- **Windows 10 (19041) ignores** `LockAppAumId`; only Windows 11 26100 has been verified.
- In a replacement lock screen `LockApplicationHost.GetForCurrentView()` returns `null`,
  so unlocking is actually done with `Application.Current.Exit()`.
- A user has exactly one lock screen provider. While this app is the provider it cannot
  launch on the desktop; switch back to the system default before testing.
