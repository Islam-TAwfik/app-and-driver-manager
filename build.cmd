@echo off
rem Builds AppDriverManager.exe with the C# compiler that comes with Windows. Close App and Driver Manager first.
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%F%\csc.exe" /nologo /codepage:65001 /optimize+ /target:winexe /platform:anycpu /out:"%~dp0AppDriverManager.exe" ^
 /win32manifest:"%~dp0app.manifest" /win32icon:"%~dp0app.ico" /resource:"%~dp0Window.xaml",Window.xaml /resource:"%~dp0Setup.xaml",Setup.xaml /resource:"%~dp0Leftovers.xaml",Leftovers.xaml /resource:"%~dp0Options.xaml",Options.xaml /resource:"%~dp0app.ico",app.ico ^
 /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Management.dll /r:System.Net.Http.dll /r:Microsoft.CSharp.dll /r:System.Xaml.dll ^
 /r:"%F%\WPF\WindowsBase.dll" /r:"%F%\WPF\PresentationCore.dll" /r:"%F%\WPF\PresentationFramework.dll" "%~dp0*.cs"
