#Requires -Version 5.1
<#
.SYNOPSIS
核验或上传 Fast Translation 的正式安装包。默认只检查本机 R2 配置与当前版本的可读性。
.DESCRIPTION
Configure 只在本机交互录入一次；Precheck 只读本地；Verify 另做公网回读；
仅 Upload 会向 R2 新建对象。此工具不发布 Release、不改清单、官网或 DNS。
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [ValidateSet('Check', 'Configure', 'Precheck', 'Verify', 'Upload')]
    [string]$Action = 'Check',
    [string]$Setup, [string]$AppDll, [string]$Manifest, [string]$OtherManifest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw '仅支持 Windows：本机凭据依赖当前用户的 DPAPI。'
}

$curl = Join-Path ([Environment]::SystemDirectory) 'curl.exe'
$store = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FastTranslationRelease/r2.clixml'
$primary = 'https://ftranslation.cn/updates/v2/version.json'
$secondary = 'https://lyw206817.github.io/FTranslation-Updates/v2/version.json'
$origin = 'https://download.ftranslation.cn/'
$pattern = '\AFastTranslation-[0-9]+\.[0-9]+\.[0-9]+-Setup\.exe\z'
$common = @('-q', '--silent', '--proto', '=https', '--connect-timeout', '15', '--max-time', '240')

function Get-R2Profile {
    if (-not (Test-Path -LiteralPath $store -PathType Leaf)) {
        throw '本机尚未配置发布桶。请在本机终端运行 -Action Configure。'
    }
    Import-Clixml -LiteralPath $store
}

function Invoke-R2Object($Config, [string]$Name, [string[]]$Options) {
    # 操作目标不能由清单或用户输入的任意 URL 决定。禁止重定向，避免把鉴权带到其他主机。
    if ($Config.Access -isnot [Security.SecureString] -or $Config.Secret -isnot [Security.SecureString] -or
        $Config.Account -cnotmatch '\A[a-f0-9]{32}\z' -or
        $Config.Bucket -cnotmatch '\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z' -or $Name -cnotmatch $pattern) {
        throw '请核对默认区域的 Cloudflare Account ID、桶名和安装包名。'
    }
    $url = "https://$($Config.Account).r2.cloudflarestorage.com/$($Config.Bucket)/$Name"
    $access = [Net.NetworkCredential]::new('', $Config.Access).Password
    $secret = [Net.NetworkCredential]::new('', $Config.Secret).Password
    # 仅通过标准输入传给系统 curl，禁止引号、换行等配置字符；密钥不进入参数、日志和明文文件。
    if ($access -cnotmatch '\A[a-zA-Z0-9_-]{16,128}\z' -or $secret -cnotmatch '\A[a-zA-Z0-9+/=_-]{16,128}\z') {
        throw '请核对 R2 的 S3 凭据格式。'
    }
    # Windows PowerShell 5.1 的子进程输入还会继承控制台 BOM，单设 OutputEncoding 仍让 curl 误读 user。
    $OutputEncoding = [Text.Encoding]::ASCII
    $encoding = [Console]::InputEncoding
    $hasBom = $encoding.GetPreamble().Length -gt 0
    try {
        if ($hasBom) { [Console]::InputEncoding = [Text.UTF8Encoding]::new($false) }
        $result = ('user = "{0}:{1}"' -f $access, $secret) | & $curl @common --config - --aws-sigv4 aws:amz:auto:s3 -o NUL @Options $url
    } finally {
        if ($hasBom) { [Console]::InputEncoding = $encoding }
    }
    if ($LASTEXITCODE) { throw "R2 传输失败（curl $LASTEXITCODE），结果未确认，请先回读，勿覆盖。" }
    return $result
}

function Test-R2Profile($Config, [version]$Next) {
    # 以当前下载包检查桶是否选对；只发 HEAD，不列举其他对象，也不把读权限当成写权限。
    $live = (Invoke-RestMethod -UseBasicParsing -Uri $primary -MaximumRedirection 0 -TimeoutSec 20).payload
    $name = "FastTranslation-$($live.version)-Setup.exe"
    if ($name -cnotmatch $pattern -or $live.url -cne "$origin$name" -or $live.size -le 0) {
        throw '当前线上清单没有可用的 R2 探测对象。'
    }
    if ($Next -and $Next -le [version]$live.version) { throw '不上传已上线或历史版本。只读核对请用 -Action Verify。' }
    $result = Invoke-R2Object $Config $name @('--head','-w','%{http_code}:%header{content-length}')
    if ($result -ne "200:$($live.size)") { throw "当前包不可读或长度不符（$result），请核对账号、桶和对象权限。" }
    Write-Host 'R2 当前版本对象可读；未执行写入。'
}

function Test-PublicSetup([string]$Url, [long]$Size, [string]$Sha) {
    $head = & $curl @common --head -o NUL -w '%{http_code}:%header{content-length}' $Url
    if ($LASTEXITCODE -or $head -ne "200:$Size") { throw "下载域名 HEAD 失败：$head，curl $LASTEXITCODE。" }
    $range = & $curl @common --range 0-31 --max-filesize 32 -o NUL -w '%{http_code}:%{size_download}:%header{content-range}' $Url
    if ($LASTEXITCODE -or $range -ne "206:32:bytes 0-31/$Size") { throw "下载域名 Range 失败：$range，curl $LASTEXITCODE。" }

    # S3 返回成功不能证明用户能下载；必须从正式域名完整回读，不能用 ETag 代替 SHA-256。
    $readback = [IO.Path]::GetTempFileName()
    try {
        $status = & $curl @common --max-filesize $Size -o $readback -w '%{http_code}:%{size_download}' $Url
        if ($LASTEXITCODE -or $status -ne "200:$Size" -or (Get-FileHash -LiteralPath $readback -Algorithm SHA256).Hash -ne $Sha) {
            throw "下载域名完整回读失败或摘要不符：$status，curl $LASTEXITCODE。"
        }
        Write-Host "公网 HEAD、Range、完整回读通过：$Url $Size 字节 SHA-256=$Sha"
    } finally {
        Remove-Item -LiteralPath $readback
    }
}

if ($Action -eq 'Configure') {
    if (Test-Path -LiteralPath $store) { throw '已有本机配置，未覆盖。' }
    $config = [pscustomobject]@{
        Account = (Read-Host 'Cloudflare Account ID').Trim()
        Bucket = (Read-Host '绑定 download.ftranslation.cn 的 R2 桶名').Trim()
        Access = Read-Host 'R2 Access Key ID' -AsSecureString
        Secret = Read-Host 'R2 Secret Access Key' -AsSecureString
    }
    Test-R2Profile $config
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($store))
    $config | Export-Clixml -LiteralPath $store -NoClobber
    Write-Host '已保存到当前 Windows 用户的本机配置。'
    return
}
if ($Action -eq 'Check') {
    Test-R2Profile (Get-R2Profile)
    return
}

if (-not ($Setup -and $AppDll -and $Manifest -and $OtherManifest)) {
    throw '请指定 -Setup、-AppDll、-Manifest 和 -OtherManifest。'
}
$file = Get-Item -LiteralPath $Setup
if ($file.Name -cnotmatch $pattern) { throw '仅允许版本化的正式安装包。' }
$pin = Join-Path $PSScriptRoot 'approved-update-key.sha256'
$tool = Join-Path $PSScriptRoot 'UpdateRelease/bin/Release/net10.0/UpdateRelease.dll'
if (-not (Test-Path -LiteralPath $tool)) { throw '请先以 Release 构建 tools/qa/UpdateRelease。' }

# 在预检到上传之间保持只读共享，防止同名构建产物被重新打包替换。
$lock = $file.Open([IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    & dotnet $tool precheck $AppDll $pin $file.FullName $Manifest $OtherManifest $primary $secondary
    if ($LASTEXITCODE) { throw '签名或正式安装包预检未通过，未上传。' }
    $signed = (Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8 | ConvertFrom-Json).payload
    if ($signed.url -cne "$origin$($file.Name)") { throw '签名清单不指向正式 R2 地址。' }
    $sha = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = $lock.Length
    if ($Action -eq 'Precheck') { Write-Host "只读预检：$($file.Name) $size 字节 SHA-256=$sha"; return }
    if ($Action -eq 'Upload') {
        $config = Get-R2Profile
        Test-R2Profile $config $signed.version
        # 将不存在的条件放在 PUT 本身，避免并发发布在 HEAD 与 PUT 之间覆盖已签名历史对象。
        $result = Invoke-R2Object $config $file.Name @(
            '--upload-file', $file.FullName, '-H', 'If-None-Match: *', '-H', "x-amz-content-sha256: $sha",
            '-H', 'Content-Type: application/octet-stream', '-w', '%{http_code}:%{size_upload}'
        )
        if ($result -like '412:*') { throw '同名对象已存在，未覆盖。请用 -Action Verify 核对原对象。' }
        if ($result -ne "200:$size") { throw "R2 上传未确认：$result。停止发布，请勿覆盖。" }
        Write-Host 'R2 已接收新对象，尚待公网回读。'
    }
    Test-PublicSetup "$origin$($file.Name)" $size $sha
} finally {
    $lock.Dispose()
}
