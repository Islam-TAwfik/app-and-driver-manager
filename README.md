# App and Driver Manager

Updates drivers and programs on Windows 11, and uninstalls programs together with what they leave behind. One small exe, in Arabic and English.

![Programs with updates](docs/programs.png)

## Install

Download `AppDriverManager.exe` from [Releases](../../releases/latest) and open it. It is its own setup: choose the shortcuts you want and press Install, or press "Run without installing".

The file is not signed, so Windows SmartScreen may warn about it. Program updates need Microsoft's App Installer (winget), which normally comes with Windows 11.

## What it does

- **Drivers:** finds newer drivers in the Microsoft Update Catalog and Windows Update. Catalog downloads are checked against Microsoft's SHA-256, and the driver must list your device. Firmware is skipped. "Select all" leaves out storage drivers.
- **Programs:** updates programs through winget. It can close a program that blocks its own update and reopen it afterwards, if you tick that option. When an update cannot go over the installed copy, "Reinstall" downloads the new version, removes the old copies and installs it.
- **Downloads:** each update shows its size, then how much is downloaded and the speed. Up to three programs, plus one driver, download while another update installs. Files are checked before use. Drivers from Windows Update do not show live progress.
- **Uninstall:** runs the program's own uninstaller, then lists leftover folders, registry keys, services, scheduled tasks and shortcuts. You choose what to delete. Folders go to the Recycle Bin and registry keys are saved to a `.reg` file first. Store apps are not listed.

![Uninstall tab](docs/uninstall.png)

- **Restart:** when an update needs one, a restart button appears after everything has finished. It never restarts on its own.

## Options

![Options tab](docs/options.png)

- Language: Arabic or English.
- Start with Windows (off at first): stays next to the clock, looks once a day and tells you when there are updates.
- Update this program automatically (on at first): when a new release is published here, the installed program downloads it, checks its SHA-256 and replaces itself. Turn it off to do this yourself from Options.

## Administrator rights

Setup asks for permission once and adds a scheduled task that starts the installer part as administrator, for your account only. After that, updates start without a Windows prompt. The window itself runs with normal rights, and the administrator part takes orders only from the installed program. Removing the program removes the task.

If you would rather be asked every time, use "Run without installing".

## Build

Run `build.cmd`. It uses the C# compiler that comes with Windows, so there is nothing to install. The developer checks are listed at the top of `App.cs`.

---

<div dir="rtl">

## مدير البرامج والتعريفات

برنامج لويندوز 11 يحدّث التعريفات والبرامج، ويزيل البرامج مع بواقيها. ملف واحد صغير بالعربية والإنجليزية.

**التثبيت:** نزّل `AppDriverManager.exe` من [صفحة الإصدارات](../../releases/latest) وافتحه، ثم اختر الاختصارات واضغط «تثبيت». الملف غير موقّع، فقد يعرض ويندوز تحذيرًا.

**الصلاحيات:** يطلب ويندوز إذنك مرة واحدة عند التثبيت، وبعدها تبدأ التحديثات دون سؤال.

**الإزالة:** راجع قائمة البواقي قبل الحذف، فقد تحتوي المجلدات على إعداداتك أو ملفاتك. المجلدات تذهب إلى سلة المحذوفات.

</div>
