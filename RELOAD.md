# Korean Translator reload adapter

The upstream checkout at af324683943a78fb316481a75d1e971c484941c4 contains only a README. The ReleasePatch project is included here. Use the original KoreanTranslator.dll from the audited release, and keep the result separate from the installed mod.

Run this folder's Build-Reload.ps1 with -GameDir, -OriginalDll and -OutputDll. It requires PowerShell 7 and the .NET 10 SDK. The output file must be new. Live testing is pending. Test two disable and enable cycles and verify there are no duplicate controls or callbacks.
