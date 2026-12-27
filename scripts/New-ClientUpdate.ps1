<#
.SYNOPSIS
Dựng máy khách từ mã nguồn này rồi đóng thành gói cập nhật đã ký.

.EXAMPLE
.\scripts\New-ClientUpdate.ps1 -Version 1.4.1 -UpdateDirectory E:\NetCafeManager-NET10\Updates -Notes 'Sửa lỗi in hóa đơn'

.PARAMETER Version
Số của bản mới. Mỗi lần phát hành cần một số chưa dùng. Bỏ trống thì lấy số trong Directory.Build.props.

.PARAMETER MinimumVersion
Máy đã cài bản này sẽ không nhận bản nào thấp hơn số này nữa. Chỉ dùng khi các bản cũ có lỗi nặng.

.PARAMETER ConfirmSeconds
Bản mới phải nối được Server trong chừng này giây, nếu không máy tự quay lại bản cũ.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [ValidateNotNullOrEmpty()] [string]$UpdateDirectory,
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version,
    [string]$KeyDirectory = (Join-Path $env:USERPROFILE 'NetCafeManager-KySo'),
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$MinimumVersion,
    [string]$Notes,
    [ValidateRange(30, 900)] [int]$ConfirmSeconds = 180
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$paths = $ExecutionContext.SessionState.Path
$UpdateDirectory = $paths.GetUnresolvedProviderPathFromPSPath($UpdateDirectory)
$KeyDirectory = $paths.GetUnresolvedProviderPathFromPSPath($KeyDirectory)
if (-not (Test-Path -LiteralPath (Join-Path $KeyDirectory 'signing-key.dpapi'))) {
    throw "Chưa có khóa ký trong $KeyDirectory. Hãy chạy New-UpdateKey.ps1 trước."
}

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
$root = Split-Path $PSScriptRoot -Parent
$work = Join-Path ([IO.Path]::GetTempPath()) ('NetCafeManager-DongGoi-' + [Guid]::NewGuid().ToString('N'))
$client = Join-Path $work 'client'
try {
    $publish = @(
        'publish', (Join-Path $root 'src\NetCafeManager.Client\NetCafeManager.Client.csproj'),
        '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:SatelliteResourceLanguages=en',
        '--artifacts-path', (Join-Path $work 'build'), '-o', $client, '-v', 'q', '-nologo')
    if ($Version) { $publish += "-p:Version=$Version" }
    & $dotnet @publish
    if ($LASTEXITCODE -ne 0) { throw 'Không dựng được máy khách.' }

    $pack = @('pack', $KeyDirectory, $client, $UpdateDirectory, '--confirm', $ConfirmSeconds)
    if ($MinimumVersion) { $pack += @('--minimum', $MinimumVersion) }
    if ($Notes) { $pack += @('--notes', $Notes) }
    & $dotnet run --project (Join-Path $root 'tools\NetCafeManager.UpdatePackager\NetCafeManager.UpdatePackager.csproj') `
        --artifacts-path (Join-Path $work 'tool') -c Release -v q -- @pack
    if ($LASTEXITCODE -ne 0) { throw 'Chưa đóng được gói, xem thông báo phía trên.' }
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
