import re
import math

NEW = r'd:/Unity/WECS-BATTLE/Client/Assets/AssetRaws/AnimationClips/Ya/Ani_Attack_03_End.anim'
OLD = NEW + '.bak'


def section(text, start_mark, end_mark):
    i = text.find(start_mark)
    j = text.find(end_mark, i)
    return text[i:j]


def blocks(seg, quat):
    out = {}
    for b in seg.split('- curve:')[1:]:
        m = re.search(r'\n\s+path: (.+)', b)
        if not m:
            continue
        path = m.group(1).strip()
        ts = [float(x) for x in re.findall(r'\n\s+time: (\S+)', b)]
        if quat:
            vals = [tuple(float(v) for v in mm) for mm in
                    re.findall(r'value: \{x: (\S+), y: (\S+), z: (\S+), w: (\S+)\}', b)]
        else:
            vals = [tuple(float(v) for v in mm) for mm in
                    re.findall(r'value: \{x: (\S+), y: (\S+), z: (\S+)\}', b)]
        out[path] = list(zip(ts, vals))
    return out


def load(path):
    t = open(path, encoding='utf-8', errors='ignore').read()
    rot = blocks(section(t, 'm_RotationCurves:', 'm_PositionCurves:'), True)
    pos = blocks(section(t, 'm_PositionCurves:', 'm_ScaleCurves:'), False)
    return pos, rot


def sample(keys, time, quat=False):
    if not keys:
        return (0.0, 0.0, 0.0, 1.0) if quat else (0.0, 0.0, 0.0)
    if time <= keys[0][0]:
        return keys[0][1]
    if time >= keys[-1][0]:
        return keys[-1][1]
    for i in range(len(keys) - 1):
        t0, v0 = keys[i]
        t1, v1 = keys[i + 1]
        if t0 <= time <= t1:
            dt = t1 - t0
            if dt <= 0:
                return v1
            r = (time - t0) / dt
            v1 = list(v1)
            if quat and sum(a * b for a, b in zip(v0, v1)) < 0:
                v1 = [-x for x in v1]
            return tuple(a + (b - a) * r for a, b in zip(v0, v1))
    return keys[-1][1]


def qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return (
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    )


def qangle(a, b):
    d = abs(sum(x * y for x, y in zip(a, b)))
    return 2 * math.degrees(math.acos(min(1.0, d)))


newpos, newrot = load(NEW)
oldpos, oldrot = load(OLD)

print('pos blocks  old/new:', len(oldpos), len(newpos))
print('rot blocks  old/new:', len(oldrot), len(newrot))

ROOT = 'Armature/Root'
HIPS = 'Armature/Root/Bip001'

print('root pos keys old/new:', len(oldpos[ROOT]), len(newpos[ROOT]))
print('hips pos keys old/new:', len(oldpos[HIPS]), len(newpos[HIPS]))
print('root rot keys old/new:', len(oldrot[ROOT]), len(newrot[ROOT]))
print('hips rot keys old/new:', len(oldrot[HIPS]), len(newrot[HIPS]))

maxpos = 0.0
maxrot = 0.0
worstpos = []
worstrot = []

for t, rp in newpos[ROOT]:
    hip = sample(newpos[HIPS], t)
    rq = sample(newrot[ROOT], t, True)
    ry, rw = rq[1], rq[3]
    if rw < 0:
        ry, rw = -ry, -rw
    yaw = 2 * math.atan2(ry, rw)
    c, s = math.cos(yaw), math.sin(yaw)

    wx = hip[0] * c + hip[2] * s + rp[0]
    wy = hip[1] + rp[1]
    wz = -hip[0] * s + hip[2] * c + rp[2]

    op = sample(oldpos[HIPS], t)
    e = math.dist((wx, wy, wz), op)
    maxpos = max(maxpos, e)
    worstpos.append((e, t))

    hq = sample(newrot[HIPS], t, True)
    wq = qmul(rq, hq)
    qe = qangle(wq, sample(oldrot[HIPS], t, True))
    maxrot = max(maxrot, qe)
    worstrot.append((qe, t))

print('max position error (m):', round(maxpos, 8))
print('max rotation error (deg):', round(maxrot, 6))

worstpos.sort(reverse=True)
worstrot.sort(reverse=True)
print('worst pos:', [(round(e, 5), round(t, 3)) for e, t in worstpos[:4]])
print('worst rot:', [(round(e, 3), round(t, 3)) for e, t in worstrot[:4]])

t0 = worstrot[0][1]
print('detail t=', t0)
print('  rootRot   ', [round(v, 5) for v in sample(newrot[ROOT], t0, True)])
print('  hipsNewRot', [round(v, 5) for v in sample(newrot[HIPS], t0, True)])
print('  oldHipsRot', [round(v, 5) for v in sample(oldrot[HIPS], t0, True)])
print('  product   ', [round(v, 5) for v in qmul(sample(newrot[ROOT], t0, True), sample(newrot[HIPS], t0, True))])

changed = [p for p in oldpos if p not in (ROOT, HIPS) and oldpos[p] != newpos.get(p)]
print('other position blocks changed:', len(changed))

changedr = [p for p in oldrot if p not in (ROOT, HIPS) and oldrot[p] != newrot.get(p)]
print('other rotation blocks changed:', len(changedr))
