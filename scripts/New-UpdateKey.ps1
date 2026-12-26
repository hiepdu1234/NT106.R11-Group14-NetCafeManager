<#
.SYNOPSIS
Tạo cặp khóa ký bản cập nhật máy khách. Chỉ làm một lần, trên máy của người phát hành.

.DESCRIPTION
signing-key.dpapi là khóa bí mật: chỉ tài khoản Windows này trên máy này đọc được. Không chép nó vào
mã nguồn, thư mục Server hay máy trạm. update-signing-key.pub là khóa công khai, nằm cạnh máy khách.
Mất khóa bí mật thì phải tạo khóa mới và cài tay lại mọi máy một lần.
#>
[CmdletBinding()]
param([string]$KeyDirectory = (Join-Path $env:USERPROFILE 'NetCafeManager-KySo'))

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$KeyDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($KeyDirectory)
$packager = Join-Path $PSScriptRoot '..\tools\NetCafeManager.UpdatePackager\NetCafeManager.UpdatePackager.csproj'
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe' }
$build = Join-Path ([IO.Path]::GetTempPath()) ('NetCafeManager-DongGoi-' + [Guid]::NewGuid().ToString('N'))
try {
    & $dotnet run --project $packager --artifacts-path $build -c Release -v q -- new-key $KeyDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Chưa tạo được khóa, xem thông báo phía trên.' }
}
finally {
    if (Test-Path -LiteralPath $build) { Remove-Item -LiteralPath $build -Recurse -Force }
}
