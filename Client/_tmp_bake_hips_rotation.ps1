param(
    [string]$Dir = 'D:\Unity\WECS-BATTLE\Client\Assets\AssetRaws\AnimationClips\Ya',
    [string[]]$Names = @('Ani_Attack_03_End'),
    [string]$RootPath = 'Armature/Root',
    [string]$HipsPath = 'Armature/Root/Bip001',
    [switch]$DryRun
)

# 把 Hips 上烘的 Y 轴转身与 XZ 位移等价拆分到 Root：
#   Root.new    = 绕 Hips 首帧位置转 yaw(t)，叠加水平位移
#   Hips.new    = R(t)^-1 * Hips.old
# 拆分前后 Armature 空间里的世界变换完全一致（spin * Hips.new + Root.new == Hips.old）。
# 与 _tmp_move_motion.ps1 的做法一致：直接改 .anim 文本，只动 m_PositionCurves / m_RotationCurves。

$ErrorActionPreference = 'Stop'
$inv = [System.Globalization.CultureInfo]::InvariantCulture
$enc = New-Object System.Text.UTF8Encoding($false)

function Fmt([double]$v) {
    $s = $v.ToString('0.##########', $inv)
    if ($s -eq '-0') { $s = '0' }
    return $s
}

function Get-Axis($k, [int]$a) {
    if ($a -eq 0) { return [double]$k.X }
    if ($a -eq 1) { return [double]$k.Y }
    if ($a -eq 2) { return [double]$k.Z }
    return [double]$k.W
}

function Sample-Vec($keys, [double]$time) {
    $n = $keys.Count
    if ($n -eq 0) { return @(0.0, 0.0, 0.0) }
    if ($time -le $keys[0].T) { return @($keys[0].X, $keys[0].Y, $keys[0].Z) }
    if ($time -ge $keys[$n - 1].T) { return @($keys[$n - 1].X, $keys[$n - 1].Y, $keys[$n - 1].Z) }
    for ($i = 0; $i -lt $n - 1; $i++) {
        if ($time -ge $keys[$i].T -and $time -le $keys[$i + 1].T) {
            $dt = [double]$keys[$i + 1].T - [double]$keys[$i].T
            if ($dt -le 0) { return @($keys[$i + 1].X, $keys[$i + 1].Y, $keys[$i + 1].Z) }
            $r = ($time - [double]$keys[$i].T) / $dt
            return @(
                ($keys[$i].X + ($keys[$i + 1].X - $keys[$i].X) * $r),
                ($keys[$i].Y + ($keys[$i + 1].Y - $keys[$i].Y) * $r),
                ($keys[$i].Z + ($keys[$i + 1].Z - $keys[$i].Z) * $r)
            )
        }
    }
    return @($keys[$n - 1].X, $keys[$n - 1].Y, $keys[$n - 1].Z)
}

function Sample-Quat($keys, [double]$time) {
    $n = $keys.Count
    if ($n -eq 0) { return @(0.0, 0.0, 0.0, 1.0) }
    if ($time -le $keys[0].T) { return @($keys[0].X, $keys[0].Y, $keys[0].Z, $keys[0].W) }
    if ($time -ge $keys[$n - 1].T) { return @($keys[$n - 1].X, $keys[$n - 1].Y, $keys[$n - 1].Z, $keys[$n - 1].W) }
    for ($i = 0; $i -lt $n - 1; $i++) {
        if ($time -ge $keys[$i].T -and $time -le $keys[$i + 1].T) {
            $dt = [double]$keys[$i + 1].T - [double]$keys[$i].T
            if ($dt -le 0) { return @($keys[$i + 1].X, $keys[$i + 1].Y, $keys[$i + 1].Z, $keys[$i + 1].W) }
            $r = ($time - [double]$keys[$i].T) / $dt
            $ax = [double]$keys[$i].X; $ay = [double]$keys[$i].Y; $az = [double]$keys[$i].Z; $aw = [double]$keys[$i].W
            $bx = [double]$keys[$i + 1].X; $by = [double]$keys[$i + 1].Y; $bz = [double]$keys[$i + 1].Z; $bw = [double]$keys[$i + 1].W
            $dot = $ax * $bx + $ay * $by + $az * $bz + $aw * $bw
            if ($dot -lt 0) { $bx = -$bx; $by = -$by; $bz = -$bz; $bw = -$bw }
            $x = $ax + ($bx - $ax) * $r
            $y = $ay + ($by - $ay) * $r
            $z = $az + ($bz - $az) * $r
            $w = $aw + ($bw - $aw) * $r
            $len = [Math]::Sqrt($x * $x + $y * $y + $z * $z + $w * $w)
            if ($len -lt 1e-9) { return @(0.0, 0.0, 0.0, 1.0) }
            return @(($x / $len), ($y / $len), ($z / $len), ($w / $len))
        }
    }
    return @($keys[$n - 1].X, $keys[$n - 1].Y, $keys[$n - 1].Z, $keys[$n - 1].W)
}

function Get-Slopes($keys, [int]$a) {
    $n = $keys.Count
    $s = @()
    for ($i = 0; $i -lt $n; $i++) { $s += 0.0 }
    if ($n -lt 2) { return $s }
    for ($i = 0; $i -lt $n; $i++) {
        if ($i -eq 0) {
            $dt = [double]$keys[1].T - [double]$keys[0].T
            $s[$i] = if ($dt -le 0) { 0.0 } else { ((Get-Axis $keys[1] $a) - (Get-Axis $keys[0] $a)) / $dt }
        }
        elseif ($i -eq $n - 1) {
            $dt = [double]$keys[$n - 1].T - [double]$keys[$n - 2].T
            $s[$i] = if ($dt -le 0) { 0.0 } else { ((Get-Axis $keys[$n - 1] $a) - (Get-Axis $keys[$n - 2] $a)) / $dt }
        }
        else {
            $dt = [double]$keys[$i + 1].T - [double]$keys[$i - 1].T
            $s[$i] = if ($dt -le 0) { 0.0 } else { ((Get-Axis $keys[$i + 1] $a) - (Get-Axis $keys[$i - 1] $a)) / $dt }
        }
    }
    return $s
}

function Get-Blocks($lines, [int]$start, [int]$end, [bool]$quat) {
    $blocks = @()
    $curStart = -1
    $times = @()
    $xs = @(); $ys = @(); $zs = @(); $ws = @()
    $path = ''

    for ($i = $start; $i -lt $end; $i++) {
        $l = $lines[$i]
        if ($l -eq '  - curve:') {
            if ($curStart -ge 0 -and $path -ne '' -and $times.Count -gt 0) {
                $keys = @()
                for ($k = 0; $k -lt $times.Count; $k++) {
                    $keys += [pscustomobject]@{ T = $times[$k]; X = $xs[$k]; Y = $ys[$k]; Z = $zs[$k]; W = $(if ($quat) { $ws[$k] } else { 0.0 }) }
                }
                $blocks += [pscustomobject]@{ Path = $path; Start = $curStart; End = $i - 1; Keys = $keys }
            }
            $curStart = $i; $times = @(); $xs = @(); $ys = @(); $zs = @(); $ws = @(); $path = ''
        }
        elseif ($l -match 'time: (\S+)$') { $times += [double]::Parse($Matches[1], $inv) }
        elseif ($quat -and $l -match 'value: \{x: (\S+), y: (\S+), z: (\S+), w: (\S+)\}') {
            $xs += [double]::Parse($Matches[1], $inv)
            $ys += [double]::Parse($Matches[2], $inv)
            $zs += [double]::Parse($Matches[3], $inv)
            $ws += [double]::Parse($Matches[4], $inv)
        }
        elseif (-not $quat -and $l -match 'value: \{x: (\S+), y: (\S+), z: (\S+)\}') {
            $xs += [double]::Parse($Matches[1], $inv)
            $ys += [double]::Parse($Matches[2], $inv)
            $zs += [double]::Parse($Matches[3], $inv)
        }
        elseif ($l -match '^    path: (.*)$') { $path = $Matches[1] }
    }

    if ($curStart -ge 0 -and $path -ne '' -and $times.Count -gt 0) {
        $keys = @()
        for ($k = 0; $k -lt $times.Count; $k++) {
            $keys += [pscustomobject]@{ T = $times[$k]; X = $xs[$k]; Y = $ys[$k]; Z = $zs[$k]; W = $(if ($quat) { $ws[$k] } else { 0.0 }) }
        }
        $blocks += [pscustomobject]@{ Path = $path; Start = $curStart; End = $end - 1; Keys = $keys }
    }

    return $blocks
}

function New-Block($keys, [string]$path, [bool]$quat) {
    $out = @('  - curve:', '      serializedVersion: 2', '      m_Curve:')
    $sa = @((Get-Slopes $keys 0), (Get-Slopes $keys 1), (Get-Slopes $keys 2))
    if ($quat) { $sa += , (Get-Slopes $keys 3) }

    for ($i = 0; $i -lt $keys.Count; $i++) {
        $out += '      - serializedVersion: 3'
        $out += "        time: $(Fmt $keys[$i].T)"
        if ($quat) {
            $out += "        value: {x: $(Fmt $keys[$i].X), y: $(Fmt $keys[$i].Y), z: $(Fmt $keys[$i].Z), w: $(Fmt $keys[$i].W)}"
            $out += "        inSlope: {x: $(Fmt $sa[0][$i]), y: $(Fmt $sa[1][$i]), z: $(Fmt $sa[2][$i]), w: $(Fmt $sa[3][$i])}"
            $out += "        outSlope: {x: $(Fmt $sa[0][$i]), y: $(Fmt $sa[1][$i]), z: $(Fmt $sa[2][$i]), w: $(Fmt $sa[3][$i])}"
            $out += '        tangentMode: 0'
            $out += '        weightedMode: 0'
            $out += '        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}'
            $out += '        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}'
        }
        else {
            $out += "        value: {x: $(Fmt $keys[$i].X), y: $(Fmt $keys[$i].Y), z: $(Fmt $keys[$i].Z)}"
            $out += "        inSlope: {x: $(Fmt $sa[0][$i]), y: $(Fmt $sa[1][$i]), z: $(Fmt $sa[2][$i])}"
            $out += "        outSlope: {x: $(Fmt $sa[0][$i]), y: $(Fmt $sa[1][$i]), z: $(Fmt $sa[2][$i])}"
            $out += '        tangentMode: 0'
            $out += '        weightedMode: 0'
            $out += '        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}'
            $out += '        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}'
        }
    }

    $out += '      m_PreInfinity: 2'
    $out += '      m_PostInfinity: 2'
    $out += '      m_RotationOrder: 4'
    $out += "    path: $path"
    return $out
}

function Get-TwistYaw([double]$x, [double]$y, [double]$z, [double]$w) {
    $len = [Math]::Sqrt($y * $y + $w * $w)
    if ($len -lt 1e-9) { return 0.0 }
    $ny = $y / $len
    $nw = $w / $len
    if ($nw -lt 0) { $ny = -$ny; $nw = -$nw }
    return 2.0 * [Math]::Atan2($ny, $nw) * 180.0 / [Math]::PI
}

function Get-DeltaAngle([double]$a, [double]$b) {
    $d = $b - $a
    while ($d -gt 180) { $d -= 360 }
    while ($d -lt -180) { $d += 360 }
    return $d
}

foreach ($name in $Names) {
    $f = Join-Path $Dir "$name.anim"
    if (-not (Test-Path $f)) { "MISSING $name"; continue }

    $t = [IO.File]::ReadAllText($f)
    $nl = if ($t.Contains("`r`n")) { "`r`n" } else { "`n" }
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($l in ($t -split "\r?\n")) { $lines.Add($l) }

    $rc = $lines.IndexOf('  m_RotationCurves:')
    $pc = $lines.IndexOf('  m_PositionCurves:')
    $sc = $lines.IndexOf('  m_ScaleCurves:')
    if ($rc -lt 0 -or $pc -lt 0 -or $sc -lt 0) { "SKIP $name (curves section missing)"; continue }

    $rotBlocks = Get-Blocks $lines ($rc + 1) $pc $true
    $posBlocks = Get-Blocks $lines ($pc + 1) $sc $false

    $rootPosBlk = $posBlocks | Where-Object { $_.Path -eq $RootPath } | Select-Object -First 1
    $hipsPosBlk = $posBlocks | Where-Object { $_.Path -eq $HipsPath } | Select-Object -First 1
    $rootRotBlk = $rotBlocks | Where-Object { $_.Path -eq $RootPath } | Select-Object -First 1
    $hipsRotBlk = $rotBlocks | Where-Object { $_.Path -eq $HipsPath } | Select-Object -First 1

    if ($null -eq $hipsPosBlk -or $null -eq $hipsRotBlk) { "SKIP $name (hips curves missing)"; continue }
    if ($null -eq $rootPosBlk -or $null -eq $rootRotBlk) { "SKIP $name (root curves missing)"; continue }

    # Root 必须是原点 + 单位旋转，否则拆分基准不成立
    $r0 = $rootPosBlk.Keys[0]
    $q0 = $rootRotBlk.Keys[0]
    $rootOffset = [Math]::Sqrt($r0.X * $r0.X + $r0.Y * $r0.Y + $r0.Z * $r0.Z)
    $rootAngle = [Math]::Abs(2.0 * [Math]::Acos([Math]::Min(1.0, [Math]::Abs(($q0.X * 0 + $q0.Y * 0 + $q0.Z * 0 + $q0.W * 1))))) * 180.0 / [Math]::PI
    if ($rootOffset -gt 0.001 -or $rootAngle -gt 1.0) { "SKIP $name (root not neutral: offset=$rootOffset angle=$rootAngle)"; continue }

    # 时间点并集
    $timeList = @()
    foreach ($k in @($hipsPosBlk.Keys)) { $timeList += [Math]::Round([double]$k.T, 4) }
    foreach ($k in @($hipsRotBlk.Keys)) { $timeList += [Math]::Round([double]$k.T, 4) }
    $times = @($timeList | Sort-Object -Unique)

    "DEBUG1 $name hipsPos=$(@($hipsPosBlk.Keys).Count) hipsRot=$(@($hipsRotBlk.Keys).Count) timeList=$(@($timeList).Count) times=$(@($times).Count)"

    $pivot = @($hipsPosBlk.Keys[0].X, $hipsPosBlk.Keys[0].Y, $hipsPosBlk.Keys[0].Z)

    $rootPosKeys = @()
    $rootRotKeys = @()
    $hipsPosKeys = @()
    $hipsRotKeys = @()

    $yawPrev = 0.0
    $yawAccum = 0.0
    $prevHipsQuat = $null

    for ($i = 0; $i -lt $times.Count; $i++) {
        $tt = $times[$i]
        $pv = Sample-Vec $hipsPosBlk.Keys $tt
        $qv = Sample-Quat $hipsRotBlk.Keys $tt

        $yaw = Get-TwistYaw $qv[0] $qv[1] $qv[2] $qv[3]
        if ($i -gt 0) { $yawAccum += Get-DeltaAngle $yawPrev $yaw }
        $yawPrev = $yaw

        $rad = $yawAccum * [Math]::PI / 180.0
        $cos = [Math]::Cos($rad)
        $sin = [Math]::Sin($rad)

        # delta 只取水平位移
        $dx = $pv[0] - $pivot[0]
        $dz = $pv[2] - $pivot[2]

        # rootpos = pivot + delta - R * pivot
        $rx = $pivot[0] * $cos + $pivot[2] * $sin
        $rz = -$pivot[0] * $sin + $pivot[2] * $cos
        $rootx = $pivot[0] + $dx - $rx
        $rooty = 0.0
        $rootz = $pivot[2] + $dz - $rz

        # hips = R^-1 * (p - rootpos)
        $vx = $pv[0] - $rootx
        $vy = $pv[1] - $rooty
        $vz = $pv[2] - $rootz
        $hx = $vx * $cos - $vz * $sin
        $hz = $vx * $sin + $vz * $cos

        # hipsQuat = R^-1 * q
        $hy = -$sin
        $hw = $cos
        $qx = $qv[0]; $qy = $qv[1]; $qz = $qv[2]; $qw = $qv[3]
        $nx = $hw * $qx + 0.0 * $qw + $hy * $qz - 0.0 * $qy
        $ny = $hw * $qy - 0.0 * $qz + $hy * $qw + 0.0 * $qx
        $nz = $hw * $qz + 0.0 * $qy - $hy * $qx + 0.0 * $qw
        $nw = $hw * $qw - 0.0 * $qx - $hy * $qy - 0.0 * $qz

        if ($null -ne $prevHipsQuat) {
            $dot = $nx * $prevHipsQuat[0] + $ny * $prevHipsQuat[1] + $nz * $prevHipsQuat[2] + $nw * $prevHipsQuat[3]
            if ($dot -lt 0) { $nx = -$nx; $ny = -$ny; $nz = -$nz; $nw = -$nw }
        }
        $prevHipsQuat = @($nx, $ny, $nz, $nw)

        $rootPosKeys += [pscustomobject]@{ T = $tt; X = $rootx; Y = $rooty; Z = $rootz; W = 0.0 }
        $rootRotKeys += [pscustomobject]@{ T = $tt; X = 0.0; Y = $hy; Z = 0.0; W = $hw }
        $hipsPosKeys += [pscustomobject]@{ T = $tt; X = $hx; Y = $vy; Z = $hz; W = 0.0 }
        $hipsRotKeys += [pscustomobject]@{ T = $tt; X = $nx; Y = $ny; Z = $nz; W = $nw }
    }

    # Root 承载的是 R 本身（绕 Y 正向），Hips 补偿用的是 R^-1：两者 Y 分量符号相反
    for ($i = 0; $i -lt $rootRotKeys.Count; $i++) {
        $c = $rootRotKeys[$i]
        $rootRotKeys[$i] = [pscustomobject]@{ T = $c.T; X = 0.0; Y = (-$c.Y); Z = 0.0; W = $c.W }
    }

    # Root 旋转曲线符号对齐
    for ($i = 1; $i -lt $rootRotKeys.Count; $i++) {
        $p = $rootRotKeys[$i - 1]
        $c = $rootRotKeys[$i]
        if (($p.X * $c.X + $p.Y * $c.Y + $p.Z * $c.Z + $p.W * $c.W) -lt 0) {
            $rootRotKeys[$i] = [pscustomobject]@{ T = $c.T; X = -$c.X; Y = -$c.Y; Z = -$c.Z; W = -$c.W }
        }
    }

    $lastRoot = $rootPosKeys[$rootPosKeys.Count - 1]
    $lastRot = $rootRotKeys[$rootRotKeys.Count - 1]
    $spin = 2.0 * [Math]::Acos([Math]::Min(1.0, [Math]::Abs($lastRot.W))) * 180.0 / [Math]::PI

    "DEBUG2 $name times=$($times.Count) rootPos=$(@($rootPosKeys).Count) rootRot=$(@($rootRotKeys).Count) hipsPos=$(@($hipsPosKeys).Count) hipsRot=$(@($hipsRotKeys).Count)"

    if ($DryRun) {
        "DRYRUN $name unionKeys=$($times.Count) hipsPos=$($hipsPosBlk.Keys.Count) hipsRot=$($hipsRotBlk.Keys.Count)"
        "   pivot=($($pivot[0]), $($pivot[1]), $($pivot[2]))"
        "   rootEnd pos=($(Fmt $lastRoot.X), $(Fmt $lastRoot.Z)) spin=$([Math]::Round($spin,2))deg"
        continue
    }

    $backup = "$f.bak"
    Copy-Item $f $backup -Force

    $repl = @()
    $repl += [pscustomobject]@{ Start = $rootPosBlk.Start; End = $rootPosBlk.End; Lines = (New-Block $rootPosKeys $RootPath $false) }
    $repl += [pscustomobject]@{ Start = $hipsPosBlk.Start; End = $hipsPosBlk.End; Lines = (New-Block $hipsPosKeys $HipsPath $false) }
    $repl += [pscustomobject]@{ Start = $rootRotBlk.Start; End = $rootRotBlk.End; Lines = (New-Block $rootRotKeys $RootPath $true) }
    $repl += [pscustomobject]@{ Start = $hipsRotBlk.Start; End = $hipsRotBlk.End; Lines = (New-Block $hipsRotKeys $HipsPath $true) }

    foreach ($r in ($repl | Sort-Object Start -Descending)) {
        $lines.RemoveRange($r.Start, $r.End - $r.Start + 1)
        $lines.InsertRange($r.Start, [string[]]$r.Lines)
    }

    [IO.File]::WriteAllText($f, [string]::Join($nl, $lines), $enc)
    "BAKED $name keys=$($times.Count) rootEnd=($(Fmt $lastRoot.X), $(Fmt $lastRoot.Z)) spin=$([Math]::Round($spin,2))deg"
}
