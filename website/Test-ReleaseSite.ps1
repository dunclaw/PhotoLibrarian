$ErrorActionPreference = 'Stop'

$siteRoot = $PSScriptRoot
$htmlPath = Join-Path $siteRoot 'index.html'
$privacyPath = Join-Path $siteRoot 'privacy.html'
$cssPath = Join-Path $siteRoot 'styles.css'
$configPath = Join-Path $siteRoot 'staticwebapp.config.json'

foreach ($requiredPath in @($htmlPath, $privacyPath, $cssPath, $configPath)) {
    if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
        throw "Required release-site file is missing: $requiredPath"
    }
}

$html = Get-Content -LiteralPath $htmlPath -Raw
$privacy = Get-Content -LiteralPath $privacyPath -Raw
$css = Get-Content -LiteralPath $cssPath -Raw
$config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json

foreach ($requiredText in @(
    '<html lang="en">',
    '<meta name="viewport"',
    '<link rel="stylesheet" href="styles.css">',
    '<h1 id="hero-title">',
    'Coming soon to Microsoft Store',
    'The public Store listing is not available yet',
    'href="help/index.html"',
    'href="privacy.html"',
    'https://github.com/dunclaw/PhotoLibrarian'
)) {
    if (-not $html.Contains($requiredText)) {
        throw "Release page is missing required content: $requiredText"
    }
}

foreach ($requiredText in @(
    '<html lang="en">',
    '<title>Privacy policy',
    'Last updated December 13, 2026',
    'does not upload your photo or video content',
    'Optional model downloads',
    'Downloads start only when you request them',
    'does not use advertising, analytics scripts, or tracking cookies',
    'href="help/index.html"',
    'href="index.html"'
)) {
    if (-not $privacy.Contains($requiredText)) {
        throw "Privacy page is missing required content: $requiredText"
    }
}

$helpGuides = @(
    'add-or-import.html',
    'find-and-organize.html',
    'people-and-tags.html',
    'edit-photos.html',
    'export-share-print.html',
    'move-back-up-recover.html'
)

$pages = [System.Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($file in Get-ChildItem -LiteralPath $siteRoot -Recurse -File -Filter '*.html') {
    $route = $file.FullName.Substring($siteRoot.Length + 1).Replace('\', '/')
    $pages.Add($route, (Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8))
}

if (-not $pages.ContainsKey('help/index.html')) {
    throw 'The release site is missing the Help home.'
}

foreach ($guide in $helpGuides) {
    if (-not $pages.ContainsKey("help/$guide") -or -not $pages['help/index.html'].Contains("href=`"$guide`"")) {
        throw "The Help home must link to help/$guide."
    }
}

$titles = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($route in $pages.Keys) {
    $page = $pages[$route]
    $titleTags = [regex]::Matches($page, '(?i)<title>\s*([^<]+?)\s*</title>')
    if ($titleTags.Count -ne 1 -or -not $titles.Add($titleTags[0].Groups[1].Value)) {
        throw "Page must have a unique title: $route"
    }

    if ([regex]::Matches($page, '(?i)<h1\b').Count -ne 1) {
        throw "Page must have one main heading: $route"
    }

    $stylesheet = 'styles.css'
    if ($route.StartsWith('help/', [StringComparison]::Ordinal)) {
        if ($page -cnotmatch '<body>\s*<a class="skip-link" href="#main-content">' -or
            $page -cnotmatch '<main\b[^>]*id="main-content"[^>]*tabindex="-1"' -or
            $page -cnotmatch '(?s)<h1\b.*?</h1>.*?<h2 id="[^"]+">') {
            throw "Help must start with a skip link to focusable main content and have navigable headings: $route"
        }
        if (-not $page.Contains('href="index.html">Help home</a>') -and $route -cne 'help/index.html') {
            throw "Help guide must link back to the Help home: $route"
        }
        $stylesheet = '../styles.css'
    }

    if ([regex]::Matches($page, '(?i)<link\b').Count -ne 1 -or
        -not $page.Contains("<link rel=`"stylesheet`" href=`"$stylesheet`">")) {
        throw "Page must load only the shared local stylesheet: $route"
    }

    if ($page -match '(?i)<(?:script|iframe|object|embed|form|base)\b|applicationinsights|google-analytics|googletagmanager|clarity\.ms' -or
        $page -match '(?i)\s(?:src|srcset|poster)\s*=\s*["''](?:https?:)?//') {
        throw "Page must not load scripts, external assets, or tracking: $route"
    }

    # Use a site subpath so absolute or escaping URLs cannot accidentally pass.
    $pageUri = [Uri] "https://release-site.invalid/site/$route"
    foreach ($link in [regex]::Matches($page, '(?i)\shref\s*=\s*(["''])(.*?)\1')) {
        $href = [Net.WebUtility]::HtmlDecode($link.Groups[2].Value)
        if ($href.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) {
            continue
        }
        $target = [Uri]::new($pageUri, $href)
        if (-not $href -or $href -match '^[/\\]|^[a-z][a-z\d+.-]*:' -or
            -not $target.AbsolutePath.StartsWith('/site/', [StringComparison]::Ordinal)) {
            throw "Expected a relative site link on ${route}: $href"
        }
        $targetRoute = [Uri]::UnescapeDataString($target.AbsolutePath.Substring('/site/'.Length))
        if ($targetRoute -ceq 'styles.css' -and -not $target.Fragment) {
            continue
        }
        if (-not $pages.ContainsKey($targetRoute)) {
            throw "Broken link on ${route}: $href"
        }
        if ($target.Fragment) {
            $id = [regex]::Escape([Uri]::UnescapeDataString($target.Fragment.Substring(1)))
            if ($pages[$targetRoute] -cnotmatch ('\sid\s*=\s*(["'']){0}\1' -f $id)) {
                throw "Missing link target on ${route}: $href"
            }
        }
    }
}

if ($css -match '(?i)@import|https?://') {
    throw 'The release page must not load external styles or resources.'
}

if ($config.globalHeaders.'Content-Security-Policy' -notmatch "script-src 'none'") {
    throw 'The static site Content Security Policy must disable scripts.'
}

Write-Output 'Release site checks passed.'
