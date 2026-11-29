"""把 Hips 上的 Y 转身 + 脚的整体位移等价拆分到 Root。

与上一版的区别：旋转中心与位移基准取「左右脚中点」的世界位置，
而不是 Hips 的位置。这样 Root.position 会跟着脚走（脚绕身体转身时
Root 位置同步移动），锁 Root 时脚回到原点。

Root.position = footMid(t) - footMid(0)      （XZ，Y 固定 0）
Root.rotation = RotY(yaw(t))
Hips.new      = R(t)^-1 * Hips.old
→ Rot*Hips.new + Root.position == Hips.old  （画面不变）

采样按原曲线的 Hermite 切线求值。
"""
import math
import os
import re
import shutil
import sys

DIR = r'd:/Unity/WECS-BATTLE/Client/Assets/AssetRaws/AnimationClips/Ya/'
NAME = sys.argv[1] if len(sys.argv) > 1 else 'Ani_Attack_03_End'
DST = DIR + NAME + '.anim'
SRC = DIR + NAME + '.anim.orig'

if not os.path.exists(SRC):
    shutil.copy(DST, SRC)

ROOT = 'Armature/Root'
HIPS = 'Armature/Root/Bip001'

PELVIS = HIPS + '/Bip001 Pelvis'
L_THIGH = PELVIS + '/Bip001 L Thigh'
L_CALF = L_THIGH + '/Bip001 L Calf'
L_FOOT = L_CALF + '/Bip001 L Foot'
R_THIGH = PELVIS + '/Bip001 R Thigh'
R_CALF = R_THIGH + '/Bip001 R Calf'
R_FOOT = R_CALF + '/Bip001 R Foot'

CHAIN_L = [ROOT, HIPS, PELVIS, L_THIGH, L_CALF, L_FOOT]
CHAIN_R = [ROOT, HIPS, PELVIS, R_THIGH, R_CALF, R_FOOT]

RE_TIME = re.compile(r'^time: (\S+)$')
RE_VALUE = re.compile(r'^value: \{(.+)\}$')
RE_IN = re.compile(r'^inSlope: \{(.+)\}$')
RE_OUT = re.compile(r'^outSlope: \{(.+)\}$')


def fmt(v):
    s = f'{v:.10g}'
    return '0' if s == '-0' else s


def parse_axis_values(body):
    return [float(p.split(':')[1]) for p in body.split(',')]


def find_mark(lines, mark):
    for i, l in enumerate(lines):
        if l.strip() == mark:
            return i
    return -1


def parse_blocks(lines, start, end):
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
        t0, t1 = keys[i][0], keys[i + 1][0]
        if t0 <= t <= t1:
            dt = t1 - t0
            if dt <= 0:
                return list(keys[i + 1][1][:dim])
            u = (t - t0) / dt
            u2, u3 = u * u, u * u * u
            h00 = 2 * u3 - 3 * u2 + 1
            h10 = u3 - 2 * u2 + u
            h01 = -2 * u3 + 3 * u2
            h11 = u3 - u2
            v0, m0 = keys[i][1], keys[i][3]
            v1, m1 = keys[i + 1][1], keys[i + 1][2]
            return [h00 * v0[k] + h10 * dt * m0[k] + h01 * v1[k] + h11 * dt * m1[k] for k in range(dim)]
    return list(keys[-1][1][:dim])


def norm_q(q):
    ln = math.sqrt(sum(v * v for v in q))
    return [v / ln for v in q] if ln > 1e-9 else [0.0, 0.0, 0.0, 1.0]


def sample_q(keys, t, prev):
    q = norm_q(hermite(keys, t, 4))
    if prev is not None and sum(a * b for a, b in zip(q, prev)) < 0:
        q = [-v for v in q]
    return q


def cross(a, b):
    return (a[1] * b[2] - a[2] * b[1],
            a[2] * b[0] - a[0] * b[2],
            a[0] * b[1] - a[1] * b[0])


def qrot(q, v):
    qv = (q[0], q[1], q[2])
    t = cross(qv, v)
    t = [2 * t[0], 2 * t[1], 2 * t[2]]
    c = cross(qv, t)
    return [v[0] + q[3] * t[0] + c[0],
            v[1] + q[3] * t[1] + c[1],
            v[2] + q[3] * t[2] + c[2]]


def qmul(a, b):
    return [
        a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
        a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
        a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
        a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2],
    ]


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


def slopes(keys, axis):
    n = len(keys)
    out = [0.0] * n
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
    keys = [[p[0], list(p[1:1 + dim])] for p in points]
    sl = [slopes(keys, a) for a in range(dim)]

    out = ['  - curve:', '      serializedVersion: 2', '      m_Curve:']
    for i, k in enumerate(keys):
        v = k[1]
        m = [s[i] for s in sl]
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
    print('section missing')
    sys.exit(1)

rot_blocks = {b[0]: b for b in parse_blocks(lines, rc + 1, pc)}
pos_blocks = {b[0]: b for b in parse_blocks(lines, pc + 1, sc)}

need = [ROOT, HIPS, PELVIS, L_THIGH, L_CALF, L_FOOT, R_THIGH, R_CALF, R_FOOT]
missing = [p for p in need if p not in pos_blocks or p not in rot_blocks]
if missing:
    print('missing bones:', missing)
    sys.exit(1)

pos_keys = {p: pos_blocks[p][3] for p in need}
rot_keys = {p: rot_blocks[p][3] for p in need}

# 时间点：Hips 位置与旋转关键帧的并集
times = sorted(set([round(k[0], 4) for k in pos_keys[HIPS]] + [round(k[0], 4) for k in rot_keys[HIPS]]))
print('times', len(times))

prevq = {}


def bone_world(chain, t):
    pos = [0.0, 0.0, 0.0]
    rot = [0.0, 0.0, 0.0, 1.0]
    for path in chain:
        q = sample_q(rot_keys[path], t, prevq.get(path))
        prevq[path] = q
        lp = hermite(pos_keys[path], t, 3)
        pw = qrot(rot, lp)
        pos = [pos[0] + pw[0], pos[1] + pw[1], pos[2] + pw[2]]
        rot = qmul(rot, q)
    return pos


foot = []
for t in times:
    lf = bone_world(CHAIN_L, t)
    rf = bone_world(CHAIN_R, t)
    foot.append((t, (lf[0] + rf[0]) / 2.0, (lf[1] + rf[1]) / 2.0, (lf[2] + rf[2]) / 2.0))

f0 = foot[0]
print('foot0', [round(v, 5) for v in f0[1:]], 'footEnd', [round(v, 5) for v in foot[-1][1:]])

# 逐帧：Root 位置跟脚，Root 旋转取 yaw
root_pos_points = []
root_rot_points = []
hips_pos_points = []
hips_rot_points = []

yaw_prev = 0.0
yaw_accum = 0.0
prev_hip_q = None
prev_hip_q2 = None

for i, t in enumerate(times):
    prevq.clear()
    q_hips = sample_q(rot_keys[HIPS], t, None)
    p_hips = hermite(pos_keys[HIPS], t, 3)

    yaw = twist_yaw(q_hips)
    if i > 0:
        yaw_accum += delta_angle(yaw_prev, yaw)
    yaw_prev = yaw

    half = math.radians(yaw_accum) / 2.0
    sy, sw = math.sin(half), math.cos(half)
    spin = [0.0, sy, 0.0, sw]
    inv = [0.0, -sy, 0.0, sw]

    # Root 位置：脚中点的绝对坐标（Root 父空间 = Armature 空间）
    rootx = foot[i][1]
    rooty = foot[i][2]
    rootz = foot[i][3]
    root_pos_points.append((t, rootx, rooty, rootz))

    # Hips 反向补偿
    v = [p_hips[0] - rootx, p_hips[1] - rooty, p_hips[2] - rootz]
    hpos = qrot(inv, v)
    hips_pos_points.append((t, hpos[0], hpos[1], hpos[2]))

    hq = qmul(inv, q_hips)
    if prev_hip_q is not None and sum(a * b for a, b in zip(hq, prev_hip_q)) < 0:
        hq = [-x for x in hq]
    prev_hip_q = hq
    hips_rot_points.append((t, hq[0], hq[1], hq[2], hq[3]))

    root_rot_points.append((t, 0.0, sy, 0.0, sw))

for i in range(1, len(root_rot_points)):
    a = root_rot_points[i - 1]
    b = root_rot_points[i]
    if a[1] * b[1] + a[2] * b[2] + a[3] * b[3] + a[4] * b[4] < 0:
        root_rot_points[i] = (b[0], -b[1], -b[2], -b[3], -b[4])

last = root_pos_points[-1]
spin_deg = 2 * math.degrees(math.acos(min(1.0, abs(root_rot_points[-1][4]))))
print('root first pos=(%s, %s, %s)' % (fmt(root_pos_points[0][1]), fmt(root_pos_points[0][2]), fmt(root_pos_points[0][3])))
print('root last  pos=(%s, %s, %s) spin=%s deg' % (fmt(last[1]), fmt(last[2]), fmt(last[3]), round(spin_deg, 2)))

repl = [
    (pos_blocks[ROOT][1], pos_blocks[ROOT][2], build_block(root_pos_points, ROOT, 3)),
    (pos_blocks[HIPS][1], pos_blocks[HIPS][2], build_block(hips_pos_points, HIPS, 3)),
    (rot_blocks[ROOT][1], rot_blocks[ROOT][2], build_block(root_rot_points, ROOT, 4)),
    (rot_blocks[HIPS][1], rot_blocks[HIPS][2], build_block(hips_rot_points, HIPS, 4)),
]

for start, end, block in sorted(repl, key=lambda x: x[0], reverse=True):
    lines[start:end + 1] = block

open(DST, 'w', encoding='utf-8', newline='').write(nl.join(lines))
print('written', DST)

# ---- 自校验 ----
newtext = open(DST, encoding='utf-8', errors='ignore').read()
newlines = newtext.split(nl)
nrot = {b[0]: b for b in parse_blocks(newlines, find_mark(newlines, 'm_RotationCurves:') + 1,
                                       find_mark(newlines, 'm_PositionCurves:'))}
npos = {b[0]: b for b in parse_blocks(newlines, find_mark(newlines, 'm_PositionCurves:') + 1,
                                       find_mark(newlines, 'm_ScaleCurves:'))}

rpk = npos[ROOT][3]
hpk = npos[HIPS][3]
rrk = nrot[ROOT][3]
hrk = nrot[HIPS][3]

maxp = 0.0
maxr = 0.0
for i, k in enumerate(rpk):
    t, rp = k[0], k[1]
    hpos = hpk[i][1]
    rq = norm_q(rrk[i][1])
    hq = hrk[i][1]
    wr = qrot(rq, hpos)
    wx = wr[0] + rp[0]
    wy = wr[1] + rp[1]
    wz = wr[2] + rp[2]
    op = hermite(pos_keys[HIPS], t, 3)
    maxp = max(maxp, math.dist((wx, wy, wz), op))

    wq = norm_q(qmul(rq, hq))
    oq = norm_q(hermite(rot_keys[HIPS], t, 4))
    d = abs(sum(a * b for a, b in zip(wq, oq)))
    maxr = max(maxr, 2 * math.degrees(math.acos(min(1.0, d))))

print('self-check position error (m): %.8f' % maxp)
print('self-check rotation error (deg): %.6f' % maxr)

fp = [k[1] for k in rpk]
print('root pos range x: %.6f ~ %.6f' % (min(p[0] for p in fp), max(p[0] for p in fp)))
print('root pos range y: %.6f ~ %.6f' % (min(p[1] for p in fp), max(p[1] for p in fp)))
print('root pos range z: %.6f ~ %.6f' % (min(p[2] for p in fp), max(p[2] for p in fp)))
