# BootDisk Builder

BootDisk Builder creates a single BIOS/UEFI bootable ISO containing selected editions from one or more Windows installers, one or more Linux live systems, and an optional WinPE environment.

![BootDisk Builder showing Windows editions, a Linux ISO, disc settings, and the build log](screenshots/bootdisk-builder.png)

## Features

- Combines Windows editions from multiple Windows ISO files into one `install.wim`.
- Supports Windows, WinPE, and several Linux live layouts, including experimental ArchISO, Miso and dracut support.
- Generates both BIOS and UEFI boot entries through GRUB and the UEFI Shell.
- Includes a disc capacity estimate with DVD, DVD DL, Blu-ray 25/50/100 GB, and unlimited options.
- Provides a quick test ISO that skips the full Windows image and Linux squashfs data.
- Opens Windows Disc Image Burner after a successful build.

## How It Differs from Traditional Tools

BootDisk Builder does not simply copy several ISOs beside each other or present ISO files from a data partition. It assembles a self-contained, custom boot disc from the contents of the source media:

- Traditional ISO tools and USB boot managers often boot Linux or Windows installers independently and leave Windows editions inside separate source ISOs.
- BootDisk Builder selects individual Windows editions, exports them with DISM, and combines them into one split `install.wim`.
- It merges the selected Windows boot files with WinPE and multiple Linux live systems in one disc filesystem.
- It generates a single GRUB menu for BIOS and Linux entries, plus UEFI-specific launcher files and Windows fallback boot entries.
- It supports optical-disc workflows that use a fixed disc capacity, rather than targeting only a removable USB device.

The result is intended for one discoverable boot menu across mixed operating-system media. A USB multi-boot utility typically launches original ISO or extracted live environments; this project instead builds one prepared disc image with a custom menu and merged Windows edition catalog.

## Requirements

- 64-bit or 32-bit Windows with .NET Framework 4.
- Administrator privileges.
- Approximately 20 GB of free space in the work folder for a normal build, plus additional temporary space for DISM.
- Internet access for the first WSL setup and for downloading the `wimboot` loader if it is not already cached.
- No separate scripts folder is needed with the release executable. It extracts the bundled ISO builder script to `%LOCALAPPDATA%\BootDiskBuilder\scripts\<version>` when it starts.

WSL setup and Linux package installation are handled automatically when possible. The builder uses Ubuntu and installs:

- `genisoimage`
- `xorriso`
- `grub-pc-bin`
- `grub-efi-amd64-bin`
- `mtools`
- `efi-shell-x64`
- `dosfstools`

If Windows requests a restart during WSL installation, restart and run the application again.

## Build the Application

Run `build.bat` or double-click it in Windows Explorer:

```bat
build.bat
```

The script uses `csc.exe` from `.NET Framework 4`, so no separate Visual Studio project or SDK is required. It embeds `app.ico` and `scripts\build_iso_shell_uefi.sh` into the executable, then creates `BootDiskBuilder.exe` in the project directory. Keep both `app.ico` and the `scripts` folder beside `build.bat` when compiling.

You can also run the existing `BootDiskBuilder.exe` directly.

## Automatic Updates

The application checks the latest stable GitHub Release in the background when it starts. If a newer version is available, it asks before downloading; it verifies the executable's SHA-256 checksum, then closes, replaces the running executable, and restarts. An internet connection is needed to check and download updates. If the repository has no published release yet, no update is offered.

To publish an update:

1. Change both assembly version attributes at the top of `Program.cs` to the new release version (for example, `1.0.1.0`).
2. Run `build.bat` and test the resulting executable.
3. Create a GitHub Release with a matching `v`-prefixed tag (for example, `v1.0.1`).
4. Attach `BootDiskBuilder.exe` and a plain-text `BootDiskBuilder.exe.sha256` containing its SHA-256 hash. Generate the checksum in PowerShell:

   ```powershell
   [IO.File]::WriteAllText(
       "BootDiskBuilder.exe.sha256",
       (Get-FileHash .\BootDiskBuilder.exe -Algorithm SHA256).Hash + "  BootDiskBuilder.exe",
       [Text.Encoding]::ASCII
   )
   ```

The checksum protects against incomplete or corrupted downloads. Only install releases you trust; the application executable is not digitally signed.

## Create a Multi-Boot ISO

1. Start `BootDiskBuilder.exe`. It requests administrator privileges.
2. Select **Add ISOs** and add Windows, Linux, and WinPE images.
3. Choose the Windows editions to include. The first detected edition named **Pro** is selected by default.
4. Select exactly one Windows ISO as the **boot base**.
5. Choose a disc type and set the work folder and output ISO path.
6. Select **Build disc image**.

The boot base supplies the boot files and should preferably be a UEFI-ready Windows 10 or Windows 11 ISO. Older or mixed Windows builds should be placed on a current boot base where possible.

### Linux layout

The builder detects these live media layouts from their files.

- Ubuntu family uses `casper/vmlinuz*` and `casper/initrd*`.
- Debian family uses `live/vmlinuz*` and `live/initrd*`.
- ArchISO uses `<base>/<arch>/airootfs.sfs` or `airootfs.erofs` and matching kernel and initramfs files under `<base>/boot/<arch>`.
- Manjaro-style Miso uses `<base>/<arch>/rootfs.sfs`, `livefs.sfs`, or `desktopfs.sfs` with matching files under `boot`.
- Fedora-style dracut live media uses `LiveOS/squashfs.img` and `images/pxeboot/vmlinuz` and `initrd.img`.

The first casper and live trees are placed at the disc root. Additional trees use `/linux/<name>`. ArchISO, Miso and dracut trees each get their own directory under `/linux`. Their GRUB entries use the disc label `MULTIBOOT` to locate the live files.

ArchISO, Miso and dracut support is experimental. Test the finished disc in BIOS and UEFI virtual machines with the full live filesystem included. Distribution releases can change their initramfs behavior. Installer-only and network-only media, Alpine, openSUSE KIWI and other layouts are not supported by these recipes.

For a local detection smoke test, compile `LayoutTests.cs` with the .NET Framework C# compiler beside the built executable and run `LayoutTests.exe`. The test creates temporary directory fixtures and checks layout recognition without mounting ISOs.
### Disc type limits

The disc selection is advisory:

| Option | Capacity |
| --- | ---: |
| DVD | 4.7 GB |
| DVD DL | 8.5 GB |
| Blu-ray 25 | 25 GB |
| Blu-ray 50 | 50 GB |
| Blu-ray 100 | 100 GB |
| No limit | Unlimited |

The application warns before exceeding the selected limit but does not prevent the build or burn operation.

## Quick Test Build

Enable **Quick test build** to create an approximately 2 GB ISO for testing boot menus in a BIOS or UEFI virtual machine. This mode uses a stand-in Windows image and skips Linux squashfs data, so it is not suitable for installation or a desktop boot test.

Test the resulting ISO before writing it to physical media.

## Burn the ISO

After a build completes:

1. Insert a recordable disc with enough capacity.
2. Select the optical drive in the Burn section.
3. Select **Burn to disc**.
4. In Windows Disc Image Burner, enable **Verify disc after burning** and start the burn.

Blank Blu-ray media must match the capacity and format supported by the optical drive.

## How It Works

The Windows application inspects and mounts each ISO, identifies its contents, exports selected Windows editions with DISM, copies Linux and WinPE files, and creates the boot folders and GRUB configuration.

The app extracts its bundled `build_iso_shell_uefi.sh` to Local AppData, then passes the prepared disc tree to WSL, where the script:

1. Creates the BIOS and UEFI GRUB components.
2. Builds an UEFI Shell startup image.
3. Adds the Windows native UEFI boot image when available.
4. Produces the final ISO with `genisoimage` and `xorriso`.

## Known Limitations

- Secure Boot must be disabled on target UEFI PCs; the generated GRUB and UEFI Shell binaries are unsigned.
- Drag and drop is not reliable while the application is elevated. Use **Add ISOs** instead.
- Split `install.swm` images are not accepted as source Windows images; use an ISO containing `sources/install.wim` or `sources/install.esd`.
- A boot base without `efi/microsoft/boot/bcd` cannot provide a UEFI Windows boot entry.
- WSL may require a restart after initial installation.
- The work folder is deleted before rebuilding when it is not empty. Keep source ISOs outside the work folder.
- A normal build removes the selected work folder only if **Delete the work folder after a successful build** is enabled.

## Troubleshooting

**The build says a tool is missing**

Run the application with internet access and let WSL setup complete. You can also install the required Ubuntu packages manually:

```sh
sudo apt-get update
sudo apt-get install -y genisoimage xorriso grub-pc-bin grub-efi-amd64-bin mtools efi-shell-x64 dosfstools
```

**Windows asks for a restart**

Restart Windows, reopen `BootDiskBuilder.exe`, and continue the build.

**The boot base is rejected for UEFI**

Choose a Windows 10 or Windows 11 ISO as the boot base. The ISO must contain `efi/microsoft/boot/bcd`.

**The ISO does not boot under UEFI**

Disable Secure Boot and test BIOS and UEFI modes separately. Confirm that the ISO was written correctly and that the machine firmware recognizes the boot media.

**No DISM error details are visible**

Check the build log inside the work folder at `build.log`, and confirm that the work drive and C: drive have enough free space.

## License

This project is licensed under the [MIT License](LICENSE).
