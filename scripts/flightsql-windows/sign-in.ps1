# Signs a person in at the sample host through its development identity provider, with the second step, and
# creates a connection key, as a person does in a browser. Used by the flight-sql-windows job: it writes the key
# to -KeyFile and masks it in the job's log, and never prints it.
#
#   pwsh scripts/flightsql-windows/sign-in.ps1 -BaseUrl https://localhost:5443 -User u-alice -KeyFile key.txt
param(
    [Parameter(Mandatory)] [string] $BaseUrl,
    [Parameter(Mandatory)] [string] $User,
    [Parameter(Mandatory)] [string] $KeyFile,
    [string] $Label = 'flight-sql-windows'
)
$ErrorActionPreference = 'Stop'
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession

# A request that fails says which one it was: the method and the path, never the query, which may hold a
# sign-in's one-time values.
function Invoke-Step([string] $Method, [string] $Url, [scriptblock] $Request) {
    try {
        (& $Request).Content
    }
    catch {
        $why = $_.Exception.Message
        for ($inner = $_.Exception.InnerException; $inner; $inner = $inner.InnerException) { $why += " <- $($inner.Message)" }
        throw "$Method $(([uri] $Url).GetLeftPart([UriPartial]::Path)) failed, or a redirect it led to: $why"
    }
}

function Get-Page([string] $Url) {
    Invoke-Step 'GET' $Url { Invoke-WebRequest -Uri $Url -WebSession $session -MaximumRedirection 10 }
}

# The hidden fields of the form on a page, with the given fields added: what a browser posts.
function Submit-Form([string] $Page, [string] $Action, [hashtable] $Fields) {
    $form = @{}
    foreach ($m in [regex]::Matches($Page, '<input type="hidden" name="([^"]+)" value="([^"]*)">')) {
        $form[[System.Net.WebUtility]::HtmlDecode($m.Groups[1].Value)] = [System.Net.WebUtility]::HtmlDecode($m.Groups[2].Value)
    }
    foreach ($name in $Fields.Keys) { $form[$name] = $Fields[$name] }
    Invoke-Step 'POST' ($BaseUrl + $Action) {
        Invoke-WebRequest -Uri ($BaseUrl + $Action) -Method Post -Body $form -WebSession $session -MaximumRedirection 10
    }
}

$authorize = Get-Page "$BaseUrl/sign-in"
$second = Submit-Form $authorize '/dev-idp/authorize/first' @{ user = $User }
$keys = Submit-Form $second '/dev-idp/authorize/complete' @{ mfa = 'true' }
$created = Submit-Form $keys '/keys' @{ label = $Label }
$match = [regex]::Match($created, '<code>(cqk_[A-Za-z0-9_-]{43})</code>')
if (-not $match.Success) { throw 'The key page showed no connection key.' }
$key = $match.Groups[1].Value
Write-Output "::add-mask::$key"
Set-Content -Path $KeyFile -Value $key -NoNewline
$userName = [regex]::Match($created, 'User name: <code>([^<]+)</code>').Groups[1].Value
Write-Output "signed in as $([System.Net.WebUtility]::HtmlDecode($userName)) and created a key"
