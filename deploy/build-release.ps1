### build-release.ps1 - izdanje kioska v4 za Windows i Linux (F5; kao v2 InnoSetup\increment-version-and-build.ps1)
###
### Zvanicno izdanje (samo Linux): deploy\build-release.cmd, koji dodaje -SkipWindows. Direktan poziv bez njega pravi i
### Windows paket.
### Upotreba (Windows, iz korena repoa ili bilo gde):
###   .\deploy\build-release.ps1                  (patch: 4.0.3 -> 4.0.4)
###   .\deploy\build-release.ps1 -Increment minor
###   .\deploy\build-release.ps1 -Increment none  (ista verzija ponovo)
###   .\deploy\build-release.ps1 -Version 4.0.0-proba -KeyPath test.key -PublicKeyPath test.pub   (proba: Installer\proba,
###                                 paketomat.ver se ne menja; sme -SkipWindows ili -SkipLinux)
###   .\deploy\build-release.ps1 -Version 4.0.0-proba3-postinst -SkipWindows -ProbaKvar postinst   (proba Agenta: namerni
###                                 kvar u .deb - zavisnost, postinst ili sporo; nikad za flotu)
###
### Rezultat (van git-a):
###   yyyyMMdd_Paketomat_Setup_<ver>_linux.zip    - toppos-kiosk_<ver>_amd64.deb + release-info.json + release-info.sig (za
###                                                 portal); zvanicno izdanje u -LinuxReleaseDir (podrazumevano
###                                                 ..\Paketomat.ServiceAgent\installer\output\linux, uz pakete Agenta),
###                                                 proba u Installer\proba
###   Installer\yyyyMMdd_Paketomat_Setup_<ver>_windows.zip  - setup.exe + release-info.json + release-info.sig (za portal)
###   Installer\deb\toppos-kiosk_<ver>_amd64.deb  - za rucnu instalaciju (sudo apt-get install ./...)
###
### Verzija: deploy\paketomat.ver (X.Y.Z). Oznaka izdanja = tacno ta verzija (Linux: ime foldera izdanja, Windows i Linux:
### verzija u inventaru; server je poredi kao tekst). Posle uspesnog build-a: nova verzija u paketomat.ver, red u
### deploy\release-history.txt (datum, verzija, commit) i lokalni git tag v<ver> (bez neupisanih izmena). Oba fajla su
### van git-a (.gitignore): stanje izdanja postoji samo na masini za izdanja; push tag-a radi korisnik.
###
### Potpis: RSA-SHA256 kljucem paketomata (isti kao v2), potpisan manifest kao ServiceAgent generate-release-info.ps1;
### svaki ZIP se na kraju proverava javnim kljucem po pravilima servera/agenta (TopPos.Release verify).
###
### Fajl je ASCII namerno (PowerShell 5.1 fajl bez BOM-a cita kao ANSI).

param(
	[ValidateSet("patch", "minor", "major", "none")]
	[string]$Increment = "patch",
	# Proba: zadata verzija bez citanja i menjanja paketomat.ver, bez istorije i tag-a.
	[string]$Version,
	[string]$KeyPath = "r:\TopPos\paketomat\paketomat-signing.key",
	[string]$PublicKeyPath,
	[string]$InnoSetupCompilerPath = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
	# Git Bash (publish.sh); ne bash.exe iz System32, koji je WSL.
	[string]$BashPath = "C:\Program Files\Git\bin\bash.exe",
	# Zvanicni Linux ZIP (folder mora postojati); proba ide u Installer\proba.
	[string]$LinuxReleaseDir,
	[switch]$SkipWindows,
	[switch]$SkipLinux,
	# Proba Agenta (4c): Linux paket sa namernim kvarom - samo uz -Version sa "proba" i -SkipWindows.
	[ValidateSet("", "zavisnost", "postinst", "sporo")]
	[string]$ProbaKvar = ""
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Set-Location $root
if (-not $PublicKeyPath) { $PublicKeyPath = Join-Path $PSScriptRoot "paketomat-signing.pub" }
if (-not $LinuxReleaseDir) { $LinuxReleaseDir = Join-Path $root "..\Paketomat.ServiceAgent\installer\output\linux" }
$LinuxReleaseDir = [System.IO.Path]::GetFullPath($LinuxReleaseDir)
$versionFile = Join-Path $PSScriptRoot "paketomat.ver"
$historyFile = Join-Path $PSScriptRoot "release-history.txt"
$outputDir = Join-Path $root "Installer"
$tool = Join-Path $root "tools\TopPos.Release\TopPos.Release.csproj"
$env:LC_ALL = "C.UTF-8"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Step($text) { Write-Host ""; Write-Host "=== $text ===" -ForegroundColor Cyan }
function Run($exe, [string[]]$arguments) {
	# Izlaz na ekran, ne u povratnu vrednost funkcije koja poziva Run.
	& $exe @arguments | Out-Host
	if ($LASTEXITCODE -ne 0) { throw "$exe nije uspeo (exit $LASTEXITCODE)" }
}

# === Provere ===
Step "Provere"
foreach ($command in @("git", "dotnet")) {
	if (-not (Get-Command $command -ErrorAction SilentlyContinue)) { throw "$command nije na PATH-u." }
}
if (-not $SkipLinux -and -not (Test-Path $BashPath)) { throw "Nema Git Bash-a: $BashPath (Git for Windows)." }
if (-not (Test-Path $KeyPath)) { throw "Nema privatnog kljuca $KeyPath - izdanje bez potpisa ne sme nastati." }
if (-not (Test-Path $PublicKeyPath)) { throw "Nema javnog kljuca $PublicKeyPath (provera paketa)." }
if (-not $SkipWindows -and -not (Test-Path $InnoSetupCompilerPath)) { throw "Nema ISCC: $InnoSetupCompilerPath (Inno Setup 6)." }
$dirty = [bool](git status --porcelain)
if ($dirty) { Write-Host "UPOZORENJE: ima neupisanih izmena - izdanje nece dobiti git tag." -ForegroundColor Yellow }

# === Verzija ===
Step "Verzija"
$probe = [bool]$Version
# Zvanicno izdanje uvek ima Linux paket (v4 je samo za Linux od 1.12.2026; build-release.cmd dodaje -SkipWindows); bez
# Linux paketa samo proba.
if (-not $probe -and $SkipLinux) { throw "-SkipLinux samo uz -Version (proba)." }
if ($SkipWindows -and $SkipLinux) { throw "-SkipWindows i -SkipLinux zajedno: nema sta da se gradi." }
if ($ProbaKvar -and -not ($probe -and $Version -like "*proba*" -and $SkipWindows)) {
	throw "-ProbaKvar samo uz -Version sa 'proba' i -SkipWindows (kvar je samo u Linux paketu)."
}
if ($ProbaKvar) { Write-Host "PROBA: Linux paket sa namernim kvarom '$ProbaKvar' - samo za probnu masinu." -ForegroundColor Yellow }
# Proba ide u poseban folder: ne sme da prepise zvanicne pakete (isti broj, isti datum).
if ($probe) { $outputDir = Join-Path $outputDir "proba" }
# Pre build-a: folder za zvanicni Linux ZIP se ne pravi sam (pogresna putanja ne sme tiho da napravi novi folder).
if (-not $probe -and -not $SkipLinux -and -not (Test-Path $LinuxReleaseDir -PathType Container)) {
	throw "Nema foldera za Linux paket: $LinuxReleaseDir (-LinuxReleaseDir)."
}
if (-not $probe) {
	if (-not (Test-Path $versionFile)) {
		throw "Nema $versionFile (van git-a, samo na masini za izdanja): upisati poslednju izdatu verziju (X.Y.Z) i vratiti release-history.txt."
	}
	$current = (Get-Content $versionFile -Raw).Trim()
	if ($current -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "paketomat.ver nije X.Y.Z: '$current'" }
	$major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]
	switch ($Increment) {
		"major" { $major++; $minor = 0; $patch = 0 }
		"minor" { $minor++; $patch = 0 }
		"patch" { $patch++ }
	}
	$Version = "$major.$minor.$patch"
	Write-Host "paketomat.ver: $current -> $Version ($Increment)"
}
else {
	Write-Host "Proba: verzija $Version (paketomat.ver se ne menja)" -ForegroundColor Yellow
}
if ($Version.Length -gt 32 -or $Version -notmatch '^[A-Za-z0-9._-]+$') { throw "Neispravna oznaka izdanja: '$Version'" }

# === Git: commit, grana, promene od prethodnog izdanja ===
$commit = (git rev-parse --short HEAD).Trim()
$branch = (git rev-parse --abbrev-ref HEAD).Trim()
$previous = $null
if (Test-Path $historyFile) {
	$last = Get-Content $historyFile | Where-Object { $_.Trim() -and -not $_.StartsWith("#") } | Select-Object -Last 1
	if ($last) { $previous = ($last -split '\s+')[2] }
	# Objavljena verzija se ne gradi ponovo: isti commit kasnije daje drugacije binarne fajlove (datum u AssemblyVersion), a
	# uredjaj sa tom verzijom (Linux: isti folder izdanja) bi odbio ili pogresno prijavio drugi sadrzaj.
	$released = Get-Content $historyFile | Where-Object { $_.Trim() -and -not $_.StartsWith("#") } | ForEach-Object { ($_ -split '\s+')[1] }
	if (-not $probe -and ($released -contains $Version)) { throw "Verzija $Version je vec izdata (release-history.txt) - nova verzija (-Increment)." }
}
$work = Join-Path $outputDir ("work-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$changesFile = Join-Path $work "changes.txt"
if ($previous) { $log = git log --pretty=format:"- %s (%h, %ai)" "$previous..HEAD" } else { $log = git log --pretty=format:"- %s (%h, %ai)" -20 }
# Agent prima manifest do 1 MiB; dugacak spisak promena se skracuje.
$log = @($log) | Select-Object -First 200
[System.IO.File]::WriteAllLines($changesFile, [string[]]@($log), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Commit $commit ($branch), promene od $(if ($previous) { $previous } else { 'poslednjih 20' }): $(@($log).Count)"

$date = Get-Date -Format "yyyyMMdd"
$results = @()
try {
	Step "Build alata"
	Run "dotnet" @("build", $tool, "-c", "Release", "--nologo", "-v", "q")
	$toolDll = Join-Path $root "tools\TopPos.Release\bin\Release\net10.0\TopPos.Release.dll"
	function Release([string[]]$arguments) { Run "dotnet" (@($toolDll) + $arguments) }
	# Sve nastaje u $work i proverava se; u Installer\ se objavljuje tek kad su svi zatrazeni paketi ispravni (neuspeh ne
	# prepisuje ranije ispravan komplet).
	$publish = @()
	function Package($platform, $installer, $installType) {
		$zip = Join-Path $work ("{0}_Paketomat_Setup_{1}_{2}.zip" -f $date, $Version, $platform)
		Release @("package", "--platform", $platform, "--installer", $installer, "--version", $Version, "--key", $KeyPath, "--out", $zip,
				"--install-type", $installType, "--git-commit", $commit, "--git-branch", $branch, "--changes", $changesFile)
		Release @("verify", "--zip", $zip, "--public-key", $PublicKeyPath, "--platform", $platform)
		return $zip
	}

	if (-not $SkipLinux) {
		Step "Linux: publish linux-x64 i .deb"
		Run $BashPath @("deploy/linux/publish.sh", "--release", $Version)
		$stage = Join-Path $root "artifacts\toppos-kiosk-$Version-linux-x64"
		$debArguments = @("deb", "--stage", $stage, "--out", $work)
		if ($ProbaKvar) { $debArguments += @("--proba-kvar", $ProbaKvar) }
		Release $debArguments
		$deb = Join-Path $work "toppos-kiosk_${Version}_amd64.deb"
		$publish += ,@($deb, (Join-Path $outputDir "deb"))
		$publish += ,@((Package "linux" $deb "deb"), $(if ($probe) { $outputDir } else { $LinuxReleaseDir }))
	}

	if (-not $SkipWindows) {
		Step "Windows: publish win-x64 i InnoSetup"
		$winPublish = Join-Path $root "artifacts\toppos-kiosk-$Version-win-x64"
		if (Test-Path $winPublish) { Remove-Item $winPublish -Recurse -Force }
		Run "dotnet" @("publish", "src/TopPos.Kiosk.Avalonia/TopPos.Kiosk.Avalonia.csproj", "-c", "Release", "-r", "win-x64", "--self-contained",
						"-p:PublishTrimmed=false", "-o", $winPublish, "--disable-build-servers", "--nologo")
		Get-ChildItem $winPublish -Filter "app-configuration*.json" | Remove-Item -Force
		# Natpis verzije u logu, zaglavlju i inventaru Agenta (paketomat.ver uz program), kao v2.
		[System.IO.File]::WriteAllText((Join-Path $winPublish "paketomat.ver"), "$Version`n", (New-Object System.Text.ASCIIEncoding))
		$setupName = "Paketomat_Setup_$Version"
		Run $InnoSetupCompilerPath @("/Q", "/DMyAppVersion=$Version", "/DSourceDir=$winPublish", "/O$work", "/F$setupName",
										(Join-Path $PSScriptRoot "windows\Paketomat.iss"))
		$publish += ,@((Package "windows" (Join-Path $work "$setupName.exe") "exe"), $outputDir)
	}

	Step "Objava"
	# Zvanicno izdanje ne prepisuje postojece fajlove (izdata verzija je nepromenljiva); proveri sve pre prvog premestanja.
	if (-not $probe) {
		foreach ($item in $publish) {
			$target = Join-Path $item[1] (Split-Path $item[0] -Leaf)
			if (Test-Path $target) { throw "Vec postoji $target - izdata verzija se ne prepisuje." }
		}
	}
	foreach ($item in $publish) {
		New-Item -ItemType Directory -Path $item[1] -Force | Out-Null
		$target = Join-Path $item[1] (Split-Path $item[0] -Leaf)
		Move-Item $item[0] $target -Force
		if ($target -like "*.zip") { $results += $target }
	}
}
finally {
	Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

# === Posle uspeha: verzija, istorija, tag ===
if (-not $probe) {
	Step "Verzija, istorija, tag"
	if ($Increment -ne "none") {
		[System.IO.File]::WriteAllText($versionFile, "$Version`n", (New-Object System.Text.ASCIIEncoding))
	}
	Add-Content -Path $historyFile -Value ("{0}`t{1}`t{2}" -f (Get-Date -Format "yyyy-MM-dd"), $Version, $commit) -Encoding ASCII
	if ($dirty) {
		Write-Host "Tag v$Version NIJE napravljen (neupisane izmene)." -ForegroundColor Yellow
	}
	else {
		git tag "v$Version" $commit
		if ($LASTEXITCODE -ne 0) { Write-Host "Tag v$Version nije napravljen (vec postoji?)." -ForegroundColor Yellow }
	}
	Write-Host "deploy\paketomat.ver i deploy\release-history.txt su azurirani (van git-a); tag se salje sa git push --tags."
}

Step "Gotovo"
foreach ($zip in $results) { Write-Host $zip -ForegroundColor Green }
