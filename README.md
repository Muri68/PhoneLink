# PhoneLink

A Mac app for using your Android phone from your Mac, over USB or Wi-Fi. It is a native SwiftUI app built around [scrcpy](https://github.com/Genymobile/scrcpy) and adb. Nothing needs to be installed on the phone.

## What it does

- **Mirror the phone** and control it with your mouse and keyboard
- **Open a phone app in its own window**, while the phone's screen stays free for something else
- **Play the phone's sound** on the Mac
- **Copy and paste** text both ways
- **Send and get files**, by drag and drop or from a file list
- **Show phone notifications** on the Mac, and warn when the phone's battery is low
- **Take screenshots and record the screen** with sound, saved to Downloads
- **Rotate the phone** between portrait and landscape

It also has a menu bar icon with the most used actions.

## What you need

- A Mac with macOS 14 or later
- An Android phone
- [Homebrew](https://brew.sh), to install scrcpy and adb
- Apple's Command Line Tools, to build the app: `xcode-select --install`

PhoneLink has been tested with scrcpy 4.1 on an Apple silicon Mac and an Oppo Reno 14F with Android 17. Other phones may behave differently, especially for rotation and notifications.

## Install

Install scrcpy and adb:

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

## Connect your phone

1. On the phone, open Settings, find **Build number** and tap it seven times to turn on Developer options. Its place in Settings depends on the phone.
2. In Developer options, turn on **USB debugging**. Some phones, such as Oppo and Xiaomi, have a second setting that allows control over USB; turn that on too if clicks do nothing.
3. Connect the phone with a USB cable, unlock it and tap **Allow**.
4. To use Wi-Fi, put the phone and the Mac on the same network and click **Go wireless**. You can then unplug the cable.

PhoneLink reconnects over Wi-Fi by itself, even if the phone's address changes. After the phone restarts, you usually need the cable and **Go wireless** once more.

## Good to know

- **USB and Wi-Fi together:** PhoneLink stays on the connection it is using. Choose the other one in the menu next to the green dot.
- **Lost connection:** open windows close when the phone disconnects. Open them again once it is back.
- **Black window:** banking and other protected apps do not allow their screen to be shown elsewhere.
- **Notifications:** macOS asks for permission the first time.

## Privacy and security

- PhoneLink talks directly to your phone through adb. It has no account and no server.
- Text marked as secret by password managers on the Mac is not sent to the phone.
- **Go wireless** opens adb on the phone's network port 5555. The phone asks before it trusts a new computer, but use this only on networks you trust. **Turn off Wi-Fi access** closes it.

## Development

```bash
swift test
```

`./build.sh` without `--install` puts the app in `dist/`. `Sources/PhoneLinkCore` holds the logic that can be tested without a phone, and `Sources/PhoneLink` holds the app.

## Credits

Mirroring, sound, recording and clipboard access are done by [scrcpy](https://github.com/Genymobile/scrcpy), by Genymobile and Romain Vimont. PhoneLink is not affiliated with scrcpy, Google or Microsoft.

## License

[MIT](LICENSE). scrcpy is a separate project with its own license (Apache 2.0).
