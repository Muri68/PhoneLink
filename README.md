# PhoneLink

Use your Android phone from your Mac or Windows PC, over USB or Wi-Fi. PhoneLink is a native app for each, built around [scrcpy](https://github.com/Genymobile/scrcpy) and adb. Nothing needs to be installed on the phone.

## What it does

- **Mirror the phone** and control it with your mouse and keyboard
- **Open a phone app in its own window**, while the phone's screen stays free for something else
- **Play the phone's sound** on the computer
- **Copy and paste** text both ways
- **Send and get files**, by drag and drop or from a file list
- **Show phone notifications** on the computer, and warn when the phone's battery is low
- **Take screenshots and record the screen** with sound, saved to Downloads
- **Rotate the phone** between portrait and landscape

It also has an icon in the menu bar (Mac) or next to the clock (Windows) with the most used actions.

## Install on Windows

The Windows version is new and marked as a test version: its windows and buttons are tested on Windows with a stand-in for the phone, and some of its phone features are tested with a real phone from a Mac, but it has not yet been used with a real phone on a Windows PC. Please [report problems](https://github.com/Muri68/PhoneLink/issues).

1. You need Windows 10 (version 1809 or later) or Windows 11.
2. Download the zip for your PC from [Releases](https://github.com/Muri68/PhoneLink/releases): **x64** for most PCs, **arm64** for PCs with a Snapdragon processor.
3. Unzip it and open **PhoneLink.exe**. Windows may say "Windows protected your PC", because the app is not signed. If you trust it, choose **More info**, then **Run anyway**.
4. PhoneLink needs scrcpy 4.1 or later. If it is missing, click **Install scrcpy**, which uses winget. Or download it from [scrcpy's page](https://github.com/Genymobile/scrcpy/blob/master/doc/windows.md), unzip it, and click **Choose its folder…**.

Closing the window leaves PhoneLink running next to the clock. Right-click its icon to quit.

## Install on a Mac

You need macOS 14 or later, [Homebrew](https://brew.sh), and Apple's Command Line Tools to build the app (`xcode-select --install`). Then install scrcpy and adb:

```bash
brew install scrcpy
brew install --cask android-platform-tools
```

Download and build PhoneLink, and copy it to Applications:

```bash
git clone https://github.com/Muri68/PhoneLink.git
cd PhoneLink
./build.sh --install
```

To update later, quit PhoneLink, then run `git pull` and `./build.sh --install` again.

PhoneLink has been tested with an Oppo Reno 14F with Android 17, using scrcpy 4.1 on an Apple silicon Mac. Other phones may behave differently, especially for rotation and notifications.

## Connect your phone

1. On the phone, open Settings, find **Build number** and tap it seven times to turn on Developer options. Its place in Settings depends on the phone.
2. In Developer options, turn on **USB debugging**. Some phones, such as Oppo and Xiaomi, have a second setting that allows control over USB; turn that on too if clicks do nothing.
3. Connect the phone with a USB cable, unlock it and tap **Allow**.
4. To use Wi-Fi, put the phone and the computer on the same network and click **Go wireless**. You can then unplug the cable.

PhoneLink reconnects over Wi-Fi by itself, even if the phone's address changes. After the phone restarts, you usually need the cable and **Go wireless** once more.

## Good to know

- **USB and Wi-Fi together:** PhoneLink stays on the connection it is using. Choose the other one in the menu next to the green dot.
- **Lost connection:** open windows close when the phone disconnects. Open them again once it is back.
- **Black window:** banking and other protected apps do not allow their screen to be shown elsewhere.
- **Notifications:** macOS asks for permission the first time. On Windows, a notification stays until you dismiss it, even if you have read it on the phone.

## Privacy and security

- PhoneLink talks directly to your phone through adb. It has no account and no server.
- Text marked as secret by password managers is not sent to the phone.
- **Go wireless** opens adb on the phone's network port 5555. The phone asks before it trusts a new computer, but use this only on networks you trust. **Turn off Wi-Fi access** closes it.

## Development

**Mac:** `swift test` runs the tests, and `./build.sh` without `--install` puts the app in `dist/`. `Sources/PhoneLinkCore` holds the logic that can be tested without a phone, and `Sources/PhoneLink` holds the app.

**Windows:** the code is in `windows/` and needs the [.NET 10 SDK](https://dotnet.microsoft.com/download) or later.

```bash
cd windows
dotnet run --project Tests
dotnet run --project App
```

`Core` holds everything except the window, `App` is the window, and `UiTest` presses the app's real buttons, with `Fake` standing in for adb and scrcpy. GitHub runs all of this for every change. On a Mac with a phone connected, `dotnet run --project Tests -- live files apps app` tries `Core` with the real phone.

## Credits

Mirroring, sound, recording and clipboard access are done by [scrcpy](https://github.com/Genymobile/scrcpy), by Genymobile and Romain Vimont. PhoneLink is not affiliated with scrcpy, Google or Microsoft.

## License

[MIT](LICENSE). scrcpy is a separate project with its own license (Apache 2.0).
