# Stavefall External Release Checklist

This checklist covers the external Microsoft Partner Center, GitHub Pages, and clean-host Windows App Certification Kit (WACK) steps required to publish a Stavefall release (such as `1.4.0`). All in-repository code, packaging scripts, notices, and 8-language store copy are maintained locally; the steps below require external accounts or tooling not present in the local/headless environment.

---

## 1. Local Pre-Release Verification Gates (Before Tagging)

Run these commands from the repository root (`Stavefall`) after all Wave 1–3 milestones are complete:

- [x] **Locked NuGet restore:**
  ```powershell
  dotnet restore Stavefall.sln --locked-mode
  ```
- [x] **Code style & formatting:**
  ```powershell
  dotnet format Stavefall.sln --verify-no-changes --no-restore
  ```
- [x] **Full build, tests & portable zips (`win-x64` & `win-arm64`):**
  ```powershell
  pwsh -File build.ps1
  ```
  Verify `0` warnings/errors, all `Stavefall.Core.Tests`, `Stavefall.App.Tests`, and `Stavefall.E2E.Tests` pass, `Melanchall.DryWetMidi.Nativeless` is absent from published runtime payloads, and fresh hook-free `dist\Stavefall-win-x64.zip` and `dist\Stavefall-win-arm64.zip` exist under the `< 150 MiB` budget.
- [ ] **WinUI 3 Store screenshots & 8-language listing validation:**
  Verify `docs/images/practice-falling-notes.png`, `docs/images/practice-split-view.png`, `docs/images/practice-auto-fingering.png`, and `docs/images/progress-and-settings.png` (and all 8-language Partner Center 1920x1080 captures from `Category=StoreScreenshots` / `Category=LocalizedStoreShowcase`) reflect the final WinUI 3 / Fluent 2 UI, then run:
  ```powershell
  python -B scripts/verify-branding-assets.py
  python -B scripts/build-store-import.py --validate-only
  ```

---

## 2. Microsoft Partner Center Product Identity (`packaging/msix/identity.json`)

`packaging/msix/identity.json` holds the public Microsoft Store manifest identity (`name`, `publisher`, `publisherDisplayName`) from Partner Center (no private Store signing secrets are committed).

- [x] Reserve the app name **Stavefall** in **Microsoft Partner Center**.
- [x] Open **Partner Center → Product management → Product identity** and copy:
  - `Package/Identity/Name` → `"name"` (`dalaboompa.Stavefall`)
  - `Package/Identity/Publisher` (`CN=...`) → `"publisher"` (`CN=A5706C59-8E62-4792-8C8B-A769CE5A0D09`)
  - `Package/Properties/PublisherDisplayName` → `"publisherDisplayName"` (`dalaboompa`)
- [x] Update `packaging/msix/identity.json` with those three values and set `"isPlaceholder": false` (do not commit private Store signing secrets).
- [ ] Build the final unsigned Store MSIX bundle from the release commit:
  ```powershell
  pwsh -File scripts/build-msix.ps1 -ForStore
  ```
  Confirm `scripts/build-msix.ps1` passes single-PRI `MakePri` merging (`resfiles` image indexing), unreferenced `.winmd` stripping, `Verify-ProjectAssets`, `Assert-NoBenchmarkHook`, and payload size gates (`<= 280 MiB` unpacked per architecture, `< 200 MiB` `.msix`, `< 350 MiB` `.msixbundle`), producing `dist\msix\Stavefall_<version>.0.msixbundle` (e.g., `Stavefall_1.4.0.0.msixbundle`).

---

## 3. Windows App Certification Kit (`appcert.exe` / WACK)

Run WACK from an **Administrator PowerShell** window on a Windows 10/11 host with the **Windows SDK / Windows App Certification Kit** installed before uploading to Partner Center:

- [x] Execute WACK directly via the packaging script (verified with WACK `10.0.28000.2957`):
  ```powershell
  pwsh -File scripts/build-msix.ps1 -ForStore -RunWack
  ```
  *(Or run manually against the built bundle:)*
  ```powershell
  & "${env:ProgramFiles(x86)}\Windows Kits\10\App Certification Kit\appcert.exe" reset
  & "${env:ProgramFiles(x86)}\Windows Kits\10\App Certification Kit\appcert.exe" test -appxpackagepath "dist\msix\Stavefall_<version>.0.msixbundle" -reportoutputpath "dist\msix\wack-report.xml"
  ```
- [x] Inspect `dist\msix\wack-report.xml` and confirm `OVERALL_RESULT` is **`PASS`** (`23/24` tests passing including Test 45 `App resources` and Test 58 `General metadata correctness`, with `0` `Stavefall.*.dll` hits in optional Test 88).
- [ ] Verify `.mid`, `.midi`, `.musicxml`, and `.mxl` file associations, launch-from-Explorer file activation, **Open Logs** (`LocalCache\Local\Stavefall\logs`), **Built-in Piano** audio output, and **Restore Backup** on a clean Windows 10/11 test install (using `-SignForLocalTest` on a non-Store test bundle).

---

## 4. GitHub Pages Verification (`docs/`)

`docs/_config.yml` excludes internal engineering, formal-proof, and store-copy files (`STORE_LISTING.md`, `STORE_LISTING_LOCALIZED.md`, `INVARIANTS_AND_PROOFS.md`, `ARCHITECTURE.md`, `DEVELOPER_GUIDE.md`, `RELEASE_CHECKLIST.md`) so only user-facing pages (`index`, `USER_GUIDE`, `privacy`, `support`) are published.

- [ ] Confirm repository **Settings → Pages** deploys from `main` branch, `/docs` folder.
- [ ] Verify live HTTPS URLs match `src/Stavefall.App/AppLinks.cs` and return HTTP `200` with rendered content:
  - `https://dalaboompa.github.io/stavefall/`
  - `https://dalaboompa.github.io/stavefall/privacy/`
  - `https://dalaboompa.github.io/stavefall/support/`
- [ ] Test clicking **Privacy Policy**, **Help & Support**, and **GitHub Repository** inside **Settings → About Stavefall** in the running app.

---

## 5. Partner Center Submission & Tagging

- [ ] Upload `dist\msix\Stavefall_<version>.0.msixbundle` (unsigned; Microsoft Store signs upon certification).
- [ ] Build and validate the 8-language Partner Center import package from `docs/STORE_LISTING.md` and `docs/STORE_LISTING_LOCALIZED.md` via `python -B scripts/build-store-import.py` (verifying Short description, Description, What's new ≤ 1,500 chars, 19 Product features, 8 localized 1920x1080 screenshots, 7 Search terms, System requirements, Category, and Privacy & Support URLs across `en-US`, `zh-CN`, `ja-JP`, `ko-KR`, `es-ES`, `fr-FR`, `de-DE`, and `ar-SA`).
- [ ] Paste the **Restricted Capability Justification (`runFullTrust`)** from `docs/STORE_LISTING.md` into Partner Center's restricted capability justification prompt.
- [ ] Complete the IARC age rating questionnaire, pricing/markets, and submit for certification.
- [ ] Once `Directory.Build.props` (`<Version>1.4.0</Version>`) and `CHANGELOG.md` (`[1.4.0]`) are finalized on the release commit, create and push tag `v1.4.0`.
