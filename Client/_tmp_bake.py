"""把 Hips 上烘的 Y 轴转身与 XZ 位移等价拆分到 Root。

Root.new = R(t)（绕 Hips 首帧位置转 yaw(t)，叠加水平位移）
Hips.new = R(t)^-1 * Hips.old
拆分前后世界变换一致：spin * Hips.new + Root.new == Hips.old

采样按原始曲线的 Hermite 切线求值（与 Unity AnimationCurve 一致），
保证新增关键帧处的位置/旋转与原曲线吻合。
"""
import math
import os
import re
import shutil
import sys

DIR = r'd:/Unity/WECS-BATTLE/Client/Assets/AssetRaws/AnimationClips/Ya/'
NAME = sys.argv[1] if len(sys.argv) > 1 else 'Ani_Attack_03_End'
SRC = DIR + NAME + '.anim.bak'
DST = DIR + NAME + '.anim'

# 首次处理时留下原始快照，重复执行始终以原始数据为源
if not os.path.exists(SRC):
    shutil.copy(DST, SRC)

ROOT = 'Armature/Root'
HIPS = 'Armature/Root/Bip001'

RE_TIME = re.compile(r'^time: (\S+)$')
RE_VALUE = re.compile(r'^value: \{(.+)\}$')
RE_IN = re.compile(r'^inSlope: \{(.+)\}$')
RE_OUT = re.compile(r'^outSlope: \{(.+)\}$')


def fmt(v):
    s = f'{v:.10g}'
    return '0' if s == '-0' else s


def parse_axis_values(body):
    out = []
    for part in body.split(','):
        out.append(float(part.split(':')[1]))
    return out


def find_mark(lines, mark):
    for i, l in enumerate(lines):
        if l.strip() == mark:
            return i
    return -1


def parse_blocks(lines, start, end):
    """返回 [(path, startLine, endLine, keys)]，key = [t, value[], inSlope[], outSlope[]]"""
    blocks = []
    starts = [i for i in range(start, end) if lines[i].startswith('  - curve:') and lines[i].strip() == '- curve:']
    for idx, s in enumerate(starts):
        e = (starts[idx + 1] - 1) if idx + 1 < len(starts) else (end - 1)
        path = None
        keys = []
        for i in range(s, e + 1):
            raw = lines[i].strip()
            m = RE_TIME.match(raw)
            if m:
                keys.append([float(m.group(1)), None, None, None])
                continue
            if not keys:
                continue
            m = RE_VALUE.match(raw)
            if m:
                keys[-1][1] = parse_axis_values(m.group(1))
                continue
            m = RE_IN.match(raw)
            if m:
                keys[-1][2] = parse_axis_values(m.group(1))
                continue
            m = RE_OUT.match(raw)
            if m:
                keys[-1][3] = parse_axis_values(m.group(1))
                continue
            if raw.startswith('path: '):
                path = raw[6:].strip()
        keys = [k for k in keys if k[1] is not None and k[2] is not None and k[3] is not None]
        if path is not None and keys:
            blocks.append((path, s, e, keys))
    return blocks


def hermite(keys, t, dim):
    if t <= keys[0][0]:
        return list(keys[0][1][:dim])
    if t >= keys[-1][0]:
        return list(keys[-1][1][:dim])
    for i in range(len(keys) - 1):
        t0 = keys[i][0]
        t1 = keys[i + 1][0]
        if t0 <= t <= t1:
            dt = t1 - t0
            if dt <= 0:
                return list(keys[i + 1][1][:dim])
            u = (t - t0) / dt
            u2 = u * u
            u3 = u2 * u
            h00 = 2 * u3 - 3 * u2 + 1
            h10 = u3 - 2 * u2 + u
            h01 = -2 * u3 + 3 * u2
            h11 = u3 - u2
            v0, m0 = keys[i][1], keys[i][3]
            v1, m1 = keys[i + 1][1], keys[i + 1][2]
            return [h00 * v0[k] + h10 * dt * m0[k] + h01 * v1[k] + h11 * dt * m1[k] for k in range(dim)]
    return list(keys[-1][1][:dim])


def sample_quat(keys, t, prev):
    q = hermite(keys, t, 4)
    ln = math.sqrt(sum(v * v for v in q))
    if ln < 1e-9:
        return [0.0, 0.0, 0.0, 1.0]
    q = [v / ln for v in q]
    if prev is not None and sum(a * b for a, b in zip(q, prev)) < 0:
        q = [-v for v in q]
    return q


def twist_yaw(q):
    y, w = q[1], q[3]
    ln = math.hypot(y, w)
    if ln < 1e-9:
        return 0.0
    y, w = y / ln, w / ln
    if w < 0:
        y, w = -y, -w
    return 2.0 * math.degrees(math.atan2(y, w))


def delta_angle(a, b):
    d = b - a
    while d > 180:
        d -= 360
    while d < -180:
        d += 360
    return d


def slopes(keys, axis, dim):
    n = len(keys)
    out = [0.0] * n
    if n < 2:
        return out
    for i in range(n):
        if i == 0:
            dt = keys[1][0] - keys[0][0]
            out[i] = 0.0 if dt <= 0 else (keys[1][1][axis] - keys[0][1][axis]) / dt
        elif i == n - 1:
            dt = keys[-1][0] - keys[-2][0]
            out[i] = 0.0 if dt <= 0 else (keys[-1][1][axis] - keys[-2][1][axis]) / dt
        else:
            dt = keys[i + 1][0] - keys[i - 1][0]
            out[i] = 0.0 if dt <= 0 else (keys[i + 1][1][axis] - keys[i - 1][1][axis]) / dt
    return out


def build_block(points, path, dim):
    quat = dim == 4
    keys = [[p[0], list(p[1:1 + dim]), None, None] for p in points]
    for axis in range(dim):
        sl = slopes(keys, axis, dim)
        for i in range(len(keys)):
            keys[i][3] = keys[i][3] or []
            if len(keys[i][3]) <= axis:
                keys[i][3] += [0.0] * (axis + 1 - len(keys[i][3]))
            keys[i][3][axis] = sl[i]

    out = ['  - curve:', '      serializedVersion: 2', '      m_Curve:']
    for i, k in enumerate(keys):
        v = k[1]
        m = k[3]
        out.append('      - serializedVersion: 3')
        out.append(f'        time: {fmt(k[0])}')
        if quat:
            out.append(f'        value: {{x: {fmt(v[0])}, y: {fmt(v[1])}, z: {fmt(v[2])}, w: {fmt(v[3])}}}')
            out.append(f'        inSlope: {{x: {fmt(m[0])}, y: {fmt(m[1])}, z: {fmt(m[2])}, w: {fmt(m[3])}}}')
            out.append(f'        outSlope: {{x: {fmt(m[0])}, y: {fmt(m[1])}, z: {fmt(m[2])}, w: {fmt(m[3])}}}')
            out.append('        tangentMode: 0')
            out.append('        weightedMode: 0')
            out.append('        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}')
            out.append('        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}')
        else:
            out.append(f'        value: {{x: {fmt(v[0])}, y: {fmt(v[1])}, z: {fmt(v[2])}}}')
            out.append(f'        inSlope: {{x: {fmt(m[0])}, y: {fmt(m[1])}, z: {fmt(m[2])}}}')
            out.append(f'        outSlope: {{x: {fmt(m[0])}, y: {fmt(m[1])}, z: {fmt(m[2])}}}')
            out.append('        tangentMode: 0')
            out.append('        weightedMode: 0')
            out.append('        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}')
            out.append('        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}')

    out.append('      m_PreInfinity: 2')
    out.append('      m_PostInfinity: 2')
    out.append('      m_RotationOrder: 4')
    out.append(f'    path: {path}')
    return out


text = open(SRC, encoding='utf-8', errors='ignore').read()
nl = '\r\n' if '\r\n' in text else '\n'
lines = text.split(nl)

rc = find_mark(lines, 'm_RotationCurves:')
pc = find_mark(lines, 'm_PositionCurves:')
sc = find_mark(lines, 'm_ScaleCurves:')
if min(rc, pc, sc) < 0:
    print('section missing', rc, pc, sc)
    sys.exit(1)

rot_blocks = parse_blocks(lines, rc + 1, pc)
pos_blocks = parse_blocks(lines, pc + 1, sc)

root_pos = next((b for b in pos_blocks if b[0] == ROOT), None)
hips_pos = next((b for b in pos_blocks if b[0] == HIPS), None)
root_rot = next((b for b in rot_blocks if b[0] == ROOT), None)
hips_rot = next((b for b in rot_blocks if b[0] == HIPS), None)

if None in (root_pos, hips_pos, root_rot, hips_rot):
    print('root/hips block missing')
    sys.exit(1)

print('src keys rootpos=%d hipspos=%d rootrot=%d hipsrot=%d' %
      (len(root_pos[3]), len(hips_pos[3]), len(root_rot[3]), len(hips_rot[3])))

r0 = root_pos[3][0][1]
q0 = root_rot[3][0][1]
root_offset = math.sqrt(sum(v * v for v in r0))
root_angle = 2 * math.degrees(math.acos(min(1.0, abs(q0[3]))))
if root_offset > 0.001 or root_angle > 1.0:
    print('root not neutral: offset=%f angle=%f' % (root_offset, root_angle))
    sys.exit(1)

# 位置与旋转各自的时间点：位置只在位置关键帧上，旋转只在旋转关键帧上，
# 避免在对方的时间点上做插值而损失精度
pos_times = [k[0] for k in hips_pos[3]]
rot_times = [k[0] for k in hips_rot[3]]

pivot = list(hips_pos[3][0][1][:3])

# --- 旋转：先算 spin 曲线，再算 Hips 补偿 ---
root_rot_points = []
hips_rot_points = []
yaw_prev = 0.0
yaw_accum = 0.0
prev_q = None

for t in rot_times:
    q = sample_quat(hips_rot[3], t, prev_q)
    prev_q = q

    yaw = twist_yaw(q)
    yaw_accum += delta_angle(yaw_prev, yaw) if root_rot_points else 0.0
    yaw_prev = yaw

    half = math.radians(yaw_accum) / 2.0
    sy, sw = math.sin(half), math.cos(half)

    # R^-1 * q, R^-1 = (0, -sy, 0, sw)
    ax, ay, az, aw = 0.0, -sy, 0.0, sw
    bx, by, bz, bw = q
    nx = aw * bx + ax * bw + ay * bz - az * by
    ny = aw * by - ax * bz + ay * bw + az * bx
    nz = aw * bz + ax * by - ay * bx + az * bw
    nw = aw * bw - ax * bx - ay * by - az * bz

    root_rot_points.append((t, 0.0, sy, 0.0, sw))
    hips_rot_points.append((t, nx, ny, nz, nw))

# Root 旋转符号连续
for i in range(1, len(root_rot_points)):
    a = root_rot_points[i - 1]
    b = root_rot_points[i]
    if a[1] * b[1] + a[2] * b[2] + a[3] * b[3] + a[4] * b[4] < 0:
        root_rot_points[i] = (b[0], -b[1], -b[2], -b[3], -b[4])

# Hips 旋转符号连续
for i in range(1, len(hips_rot_points)):
    a = hips_rot_points[i - 1]
    b = hips_rot_points[i]
    if a[1] * b[1] + a[2] * b[2] + a[3] * b[3] + a[4] * b[4] < 0:
        hips_rot_points[i] = (b[0], -b[1], -b[2], -b[3], -b[4])

# --- 位置：在每个位置时间点上取 spin（从旋转曲线 Hermite 采样） ---
root_pos_points = []
hips_pos_points = []
yaw_prev = 0.0
yaw_accum = 0.0
prev_q = None
qi = 0

for t in pos_times:
    p = hermite(hips_pos[3], t, 3)

    # 用旋转曲线在该时间的值累计 yaw
    q = sample_quat(hips_rot[3], t, prev_q)
    prev_q = q
    yaw = twist_yaw(q)
    yaw_accum += delta_angle(yaw_prev, yaw) if qi > 0 else 0.0
    yaw_prev = yaw
    qi += 1

    rad = math.radians(yaw_accum)
    c, s = math.cos(rad), math.sin(rad)

    dx = p[0] - pivot[0]
    dz = p[2] - pivot[2]

    rx = pivot[0] * c + pivot[2] * s
    rz = -pivot[0] * s + pivot[2] * c
    rootx = pivot[0] + dx - rx
    rooty = 0.0
    rootz = pivot[2] + dz - rz

    vx, vy, vz = p[0] - rootx, p[1] - rooty, p[2] - rootz
    hx = vx * c - vz * s
    hz = vx * s + vz * c

    root_pos_points.append((t, rootx, rooty, rootz))
    hips_pos_points.append((t, hx, vy, hz))

last_rot = root_rot_points[-1]
spin = 2 * math.degrees(math.acos(min(1.0, abs(last_rot[4]))))
print('pos keys %d, rot keys %d' % (len(root_pos_points), len(root_rot_points)))
print('root end pos=(%s, %s) spin=%s deg' % (fmt(root_pos_points[-1][1]), fmt(root_pos_points[-1][3]), round(spin, 2)))

repl = [
    (root_pos[1], root_pos[2], build_block(root_pos_points, ROOT, 3)),
    (hips_pos[1], hips_pos[2], build_block(hips_pos_points, HIPS, 3)),
    (root_rot[1], root_rot[2], build_block(root_rot_points, ROOT, 4)),
    (hips_rot[1], hips_rot[2], build_block(hips_rot_points, HIPS, 4)),
]

for start, end, block in sorted(repl, key=lambda x: x[0], reverse=True):
    lines[start:end + 1] = block

open(DST, 'w', encoding='utf-8', newline='').write(nl.join(lines))
print('written', DST)

# ---- 自校验：重读写回结果，与源曲线的 Hermite 采样比对 ----
newtext = open(DST, encoding='utf-8', errors='ignore').read()
newlines = newtext.split(nl)
nrc = find_mark(newlines, 'm_RotationCurves:')
npc = find_mark(newlines, 'm_PositionCurves:')
nsc = find_mark(newlines, 'm_ScaleCurves:')
nrot = parse_blocks(newlines, nrc + 1, npc)
npos = parse_blocks(newlines, npc + 1, nsc)

nrootpos = next(b for b in npos if b[0] == ROOT)[3]
nhipspos = next(b for b in npos if b[0] == HIPS)[3]
nrootrot = next(b for b in nrot if b[0] == ROOT)[3]
nhipsrot = next(b for b in nrot if b[0] == HIPS)[3]


def norm_quat(q):
    ln = math.sqrt(sum(v * v for v in q))
    return [v / ln for v in q] if ln > 1e-9 else [0.0, 0.0, 0.0, 1.0]


def yaw_of(q):
    y, w = q[1], q[3]
    if w < 0:
        y, w = -y, -w
    return 2 * math.atan2(y, w)


maxp = 0.0
for k in nrootpos:
    t, rp = k[0], k[1]
    hp = next(x[1] for x in nhipspos if abs(x[0] - t) < 1e-6)
    rq = norm_quat(hermite(nrootrot, t, 4))
    yaw = yaw_of(rq)
    c, s = math.cos(yaw), math.sin(yaw)
    wx = hp[0] * c + hp[2] * s + rp[0]
    wy = hp[1] + rp[1]
    wz = -hp[0] * s + hp[2] * c + rp[2]
    op = hermite(hips_pos[3], t, 3)
    maxp = max(maxp, math.dist((wx, wy, wz), op))

maxr = 0.0
for k in nrootrot:
    t, rq = k[0], k[1]
    hq = next(x[1] for x in nhipsrot if abs(x[0] - t) < 1e-6)
    wq = norm_quat([
        rq[3] * hq[0] + rq[0] * hq[3] + rq[1] * hq[2] - rq[2] * hq[1],
        rq[3] * hq[1] - rq[0] * hq[2] + rq[1] * hq[3] + rq[2] * hq[0],
        rq[3] * hq[2] + rq[0] * hq[1] - rq[1] * hq[0] + rq[2] * hq[3],
        rq[3] * hq[3] - rq[0] * hq[0] - rq[1] * hq[1] - rq[2] * hq[2],
    ])
    oq = norm_quat(hermite(hips_rot[3], t, 4))
    d = abs(sum(a * b for a, b in zip(wq, oq)))
    maxr = max(maxr, 2 * math.degrees(math.acos(min(1.0, d))))

print('self-check position error (m): %.8f' % maxp)
print('self-check rotation error (deg): %.6f' % maxr)
