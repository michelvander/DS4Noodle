# DS4 Noodle

DS4 Noodle is a modified version (fork) of **[DS4Windows](https://github.com/schmaldeo/DS4Windows)**,
the program that lets you use DualShock 4, DualSense, Switch Pro and JoyCon controllers on Windows
by emulating an Xbox 360 (or DualShock 4) controller through the ViGEmBus driver.

## Origin and credits

DS4 Noodle is based on the work of many people. The original lineage is:

- **DS4Tool** by InhexSTER, HecticSeptic and electrobrains, and Scarlet.Crush's DS3/DS4 tools
- **DS4Windows** by [Jays2Kings](https://github.com/Jays2Kings/DS4Windows)
- **DS4Windows** by [Ryochan7](https://github.com/Ryochan7/DS4Windows)
- **DS4Windows** by [schmaldeo](https://github.com/schmaldeo/DS4Windows), the direct base of this fork

See [`contributors.txt`](contributors.txt) for the contributors of the original project and
[`NOTICE.txt`](NOTICE.txt) for third-party code included in the source.

DS4 Noodle is **not** affiliated with or endorsed by the authors of DS4Windows.

## What was changed

This fork was modified by michelvander starting in November 2026. Main changes relative to
schmaldeo/DS4Windows:

- **Mouse Aim**: mouse input mapped to the virtual controller's right stick, with calibration tools
- **"Underground" redesign** of the user interface
- **Renamed product**: DS4 Noodle (`DS4Noodle.exe`), able to run alongside an original DS4Windows install
- **License activation** system (trial and full license)

The full list of changes is in the commit history of this repository.

## Building

Requirements: .NET 8 SDK on Windows.

```
build-mouseaim.bat
```

The build goes to `OUT\ds4-noodle` and a clean distribution zip to `OUT\dist`.

## Requirements to run

- Windows 10 or newer
- Microsoft .NET 8.0 Desktop Runtime ([x64](https://dotnet.microsoft.com/en-us/download/dotnet/thank-you/runtime-desktop-8.0.0-windows-x64-installer))
- Visual C++ 2015-2022 Redistributable ([x64](https://aka.ms/vs/17/release/vc_redist.x64.exe))
- [ViGEmBus](https://vigembusdriver.com/) driver
- A supported controller (first-party hardware only)
- Disable **PlayStation Configuration Support** and **Xbox Configuration Support** in Steam

## License

DS4 Noodle, like DS4Windows, is licensed under the terms of the **GNU General Public License
version 3**. The full text is in [`LICENSE.txt`](LICENSE.txt) and at
<https://www.gnu.org/licenses/gpl-3.0.txt>.

Anyone who receives a copy of DS4 Noodle has the right to its complete corresponding source code
under the same license.

## DS4 Noodle 3.6 — 2026-12-11

This modified release adds optional trial enrollment, local license verification, offline file import and background checks for online keys approximately every 30 days. An offline file is permanent for the specified machine. Existing activation data migrates to Windows user protection. Keep your original key in case you roll back or reinstall Windows.

Build on Windows with .NET 8 SDK using `dotnet publish DS4Windows/DS4WinWPF.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false`. Run licensing checks with `dotnet run --project utils/LicenseChecks`. The update archive omits user profiles. Install the full package in a new folder to avoid replacing settings.
