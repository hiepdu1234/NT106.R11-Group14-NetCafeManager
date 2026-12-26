# Đọc log của Server cho dễ xem. Chỉ đọc, không sửa hay xóa gì; dùng được cả khi Server đang chạy.
# Ví dụ:
#   .\Show-ServerLog.ps1 -Problems                 các cảnh báo và lỗi hôm nay
#   .\Show-ServerLog.ps1 -Machine MAY-05 -Last 200 chuyện của một máy
#   .\Show-ServerLog.ps1 -Connection 12 -Day 2026-12-26
#   .\Show-ServerLog.ps1 -Request <mã yêu cầu>     mọi dòng của một yêu cầu
param(
    [string]$Directory,
    [datetime]$Day=(Get-Date),
    [switch]$Problems,
    [string]$Machine,
    [string]$EventName,
    [string]$Request,
    [long]$Connection,
    [ValidateRange(1,1000000)][int]$Last=100
)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.Encoding]::UTF8
if(-not $Directory){ $Directory=$env:NETCAFE_LOG_DIRECTORY }
if(-not $Directory){ $Directory=Join-Path $PSScriptRoot 'Logs' }
if(-not (Test-Path -LiteralPath $Directory -PathType Container)){ throw "Không có thư mục log: $Directory" }

$name='server-{0:yyyyMMdd}' -f $Day
$files=@(Get-ChildItem -LiteralPath $Directory -File -Filter "$name*.jsonl" |
    Where-Object { $_.Name -match "^$name(-\d+)?\.jsonl$" } |
    Sort-Object { if($_.Name -match '-(\d+)\.jsonl$' -and $Matches[1].Length -lt 8){ [int]$Matches[1] } else { 1 } })
if($files.Count -eq 0){ Write-Output ("Ngày {0:dd/MM/yyyy} không có log trong {1}." -f $Day,$Directory); return }

$found=New-Object 'Collections.Generic.Queue[object]'
foreach($file in $files){
    # Server vẫn mở tệp này để ghi.
    $stream=[IO.File]::Open($file.FullName,'Open','Read','ReadWrite,Delete')
    $reader=New-Object IO.StreamReader($stream,[Text.Encoding]::UTF8)
    try {
        while($null -ne ($raw=$reader.ReadLine())){
            # So chữ trước cho nhanh, rồi mới đọc JSON để so đúng trường.
            if($Problems -and $raw.Contains('"level":"INFO"')){ continue }
            if($Machine -and $raw.IndexOf($Machine,[StringComparison]::OrdinalIgnoreCase) -lt 0){ continue }
            if($EventName -and $raw.IndexOf($EventName,[StringComparison]::OrdinalIgnoreCase) -lt 0){ continue }
            if($Request -and -not $raw.Contains($Request)){ continue }
            if($Connection -and -not $raw.Contains("`"connection`":$Connection,")){ continue }
            $found.Enqueue($raw)
            # Dư ra một ít, vì dòng khớp chữ chưa chắc khớp trường.
            if($found.Count -gt $Last*4+1000){ [void]$found.Dequeue() }
        }
    }
    finally { $reader.Dispose() }
}

$lines=foreach($raw in $found){
    try { $line=$raw | ConvertFrom-Json } catch { continue }   # dòng dở dang khi máy tắt đột ngột
    if($Problems -and $line.level -eq 'INFO'){ continue }
    if($Machine -and $line.machine -ne $Machine){ continue }
    if($EventName -and $line.event -ne $EventName){ continue }
    if($Request -and $line.request -ne $Request){ continue }
    $line
}
if(-not $lines){ Write-Output 'Không có dòng nào khớp.'; return }

$own='time','level','event','connection','machine','type','success','code','error','elapsedMs','text','stack'
foreach($line in ($lines | Select-Object -Last $Last)){
    $time=if($line.time -is [datetime]){ $line.time.ToString('HH:mm:ss.fff') } else { ([string]$line.time).Substring(11,12) }
    $who=if($line.connection){ '#{0} {1}' -f $line.connection,$line.machine } else { '' }
    $took=if($null -ne $line.elapsedMs){ '{0} ms' -f $line.elapsedMs } else { '' }
    $code=if($line.code){ $line.code } else { $line.error }
    # Mọi trường khác mà Server ghi kèm, rồi tới câu chữ.
    $rest=@($line.type,$code,$took)+@($line.PSObject.Properties | Where-Object { $own -notcontains $_.Name } | ForEach-Object { "$($_.Name)=$($_.Value)" })+$line.text
    '{0} {1,-7} {2,-19} {3,-14} {4}' -f $time,$line.level,$line.event,$who,(($rest | Where-Object { $_ }) -join ' ')
    if($Problems -and $line.stack){ ($line.stack -split "`r?`n" | Select-Object -First 6) }
}
