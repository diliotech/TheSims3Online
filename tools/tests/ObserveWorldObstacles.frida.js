// REA QA script. Prepend a const worldObstacleTrial with the disposable game's
// pid, the lower-case car GUID (high:low), and optional labelled sample points.
// A position/transform call for that car on the simulator thread triggers a
// bounded comparison. No world objects, transforms, or routing state are edited.
const exe = Process.getModuleByName('TS3W.exe');
if (Process.id !== worldObstacleTrial.pid || Process.arch !== 'ia32' ||
    Checksum.compute('sha256', File.readAllBytes(exe.path)) !==
        '10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609')
    throw Error('Expected the inspected 32-bit Steam test process');

const va = n => exe.base.add(n - 0x400000);
const getSpatialManager = new NativeFunction(va(0x686a90), 'pointer', [], 'mscdecl');
const collect = new NativeFunction(va(0x686c70), 'uint8',
    ['pointer', 'pointer', 'float', 'int', 'pointer', 'int'], 'thiscall');
const objectPosition = new NativeFunction(va(0x744db0), 'pointer',
    ['pointer', 'uint32', 'uint32'], 'mscdecl');
const objectBounds = new NativeFunction(va(0x744cb0), 'pointer',
    ['pointer', 'uint32', 'uint32'], 'mscdecl');
const isSimRoutable = new NativeFunction(va(0x785280), 'uint8', ['float', 'float'], 'mscdecl');
const intersects = new NativeFunction(va(0x794730), 'uint8',
    ['uint32', 'uint32', 'uint32', 'uint32', 'pointer'], 'mscdecl');
const rayCast = new NativeFunction(va(0x681e50), 'uint8',
    ['pointer', 'pointer', 'uint32', 'pointer'], 'thiscall');
const releaseVector = new NativeFunction(va(0x4e3f70), 'void', ['pointer'], 'mscdecl');
const scratch = Memory.alloc(239);
const center = scratch.add(15).and(ptr('0xfffffff0'));
const vector = center.add(16);
const position = vector.add(16);
const transform = position.add(16);
const bounds = transform.add(64);
const ray = bounds.add(32);
const rayResult = ray.add(32);
const points = worldObstacleTrial.points || [];
if (points.length > 12 || points.some(sample => !Array.isArray(sample.xyz) ||
    sample.xyz.length !== 3 || sample.xyz.some(value => !Number.isFinite(value)) ||
    (sample.heading !== undefined && !Number.isFinite(sample.heading))))
    throw Error('Expected at most twelve finite world-coordinate samples');

function xyz(ptr) {
    return [0, 4, 8].map(offset => ptr.add(offset).readFloat());
}

function cast(manager, sample) {
    // The original terrain callback calls this on the manager's spatial tree.
    const tree = manager.add(8).readPointer();
    if (tree.isNull()) return;
    const limit = 6;
    for (const direction of [[1, 0, 0], [-1, 0, 0], [0, 0, 1], [0, 0, -1], [0, -1, 0]]) {
        const origin = sample.xyz.slice();
        origin[1] += direction[1] === 0 ? 0.75 : 3;
        [...origin, 1, ...direction, 0].forEach((value, i) => ray.add(i * 4).writeFloat(value));
        for (const mask of [0x10010, 0x100ff]) {
            const found = rayCast(tree, ray, mask, rayResult) !== 0;
            const distance = found ? rayResult.add(32).readFloat() : null;
            const close = found && Number.isFinite(distance) && distance >= 0 && distance <= limit;
            const shape = close ? rayResult.add(36).readPointer() : NULL;
            send({ type: 'world-ray', label: sample.label, origin, direction, mask, distance,
                point: close ? xyz(rayResult) : null, normal: close ? xyz(rayResult.add(16)) : null,
                id: shape.isNull() ? null :
                    shape.add(68).readU32().toString(16) + ':' + shape.add(64).readU32().toString(16) });
        }
    }
}

function visit(manager, sample, mask, carLow, carHigh) {
    sample.xyz.forEach((value, index) => center.add(index * 4).writeFloat(value));
    center.add(12).writeFloat(1);
    vector.writePointer(NULL);
    vector.add(4).writePointer(NULL);
    vector.add(8).writePointer(NULL);
    vector.add(12).writePointer(va(0x1003d7c));
    if (sample.heading !== undefined) {
        const x = Math.sin(sample.heading), z = Math.cos(sample.heading);
        [z, 0, -x, 0, 0, 1, 0, 0, x, 0, z, 0, ...sample.xyz, 1].forEach(
            (value, index) => transform.add(index * 4).writeFloat(value));
    }
    try {
        const result = collect(manager, center, 5, mask, vector, 0);
        const begin = vector.readPointer();
        const end = vector.add(4).readPointer();
        const size = end.sub(begin).toInt32();
        if (size < 0 || size % 8 !== 0 || size > 65536)
            throw Error('Unexpected native GUID vector');
        const items = [];
        for (let offset = 0; offset < Math.min(size, 384); offset += 8) {
            const low = begin.add(offset).readU32();
            const high = begin.add(offset + 4).readU32();
            if (low === carLow && high === carHigh) continue;
            objectPosition(position, low, high);
            objectBounds(bounds, low, high);
            const hit = sample.heading === undefined ? null :
                intersects(carLow, carHigh, low, high, transform) !== 0;
            items.push({ id: high.toString(16) + ':' + low.toString(16), xyz: xyz(position),
                bounds: [xyz(bounds), xyz(bounds.add(12))], footprintHit: hit });
        }
        return { label: sample.label, point: sample.xyz, simRoutable: isSimRoutable(sample.xyz[0], sample.xyz[2]) !== 0,
            selector: mask, result, total: size / 8, items };
    } finally {
        const allocated = vector.readPointer();
        if (!allocated.isNull()) releaseVector(allocated);
    }
}

let last = 0;
let batches = 0;
function observe(poseOffset) {
    return {
        onEnter() {
            if (batches >= (points.length ? 1 : 24) || this.threadId !== va(0x11d8a8c).readU32()) return;
            const now = Date.now();
            if (now - last < 500) return;
            const sp = this.context.sp;
            const low = sp.add(4).readU32(), high = sp.add(8).readU32();
            const guid = high.toString(16) + ':' + low.toString(16);
            if (guid !== worldObstacleTrial.guid) return;
            const manager = getSpatialManager();
            if (manager.isNull()) return;
            const samples = points.length ? points : [{ label: 'car', xyz: xyz(sp.add(poseOffset)) }];
            if (samples.some(sample => sample.xyz.some(value => !Number.isFinite(value)))) return;
            last = now;
            batches++;
            for (const sample of samples) {
                // 4 is the world-editor category; 11 includes the low 16 spatial categories.
                send(visit(manager, sample, 4, low, high));
                send(visit(manager, sample, 11, low, high));
                if (worldObstacleTrial.rays === true) cast(manager, sample);
            }
        }
    };
}

Interceptor.attach(va(0x744e30), observe(12));
Interceptor.attach(va(0x744b90), observe(60));
if (worldObstacleTrial.sampleOnRead && points.length) {
    const [carHigh, carLow] = worldObstacleTrial.guid.split(':').map(value => parseInt(value, 16));
    Interceptor.attach(va(0x744db0), {
        onEnter() {
            if (batches || this.threadId !== va(0x11d8a8c).readU32()) return;
            const manager = getSpatialManager();
            if (manager.isNull()) return;
            batches++;
            for (const sample of points) {
                send(visit(manager, sample, 4, carLow, carHigh));
                send(visit(manager, sample, 11, carLow, carHigh));
                if (worldObstacleTrial.rays === true) cast(manager, sample);
            }
        }
    });
}
send({ type: 'world-obstacle-observer-ready', pid: Process.id });
