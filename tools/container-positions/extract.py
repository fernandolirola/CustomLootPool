"""Writes wwwroot/maps/container-positions.json from the game's scene files. Usage: python extract.py <game folder>"""
import collections, json, math, os, re, struct, sys
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import UnityPy
from UnityPy.enums import ClassIDType

OUTPUT = Path(__file__).resolve().parents[2] / "wwwroot" / "maps" / "container-positions.json"
SOURCE = ("Extracted from the game scene files (levelN) with tools/container-positions; "
          "Unity world coordinates, matched by container instance Id.")
TEXT = re.compile(rb"[A-Za-z0-9_\-. \[\]()]{2,120}")
# The blackout Lab loads the normal Lab scene, but the Infected Lab scene holds more of its Ids
SCENE_OF = {"laboratory_dark": "laboratory"}


def container_ids(game):
    maps = {}
    for path in sorted((game / "SPT_Runtime/SPT_Data/database/locations").glob("*/staticContainers.json")):
        containers = json.loads(path.read_text(encoding="utf-8-sig")).get("staticContainers", [])
        if containers:
            maps[path.parent.name] = {c["template"]["Id"] for c in containers}
    return maps


def find_id(raw, known):
    """First length-prefixed string near the start of a component that is a known container Id"""
    for match in TEXT.finditer(raw, 28, min(len(raw), 420)):
        # The length prefix can itself look like text
        for start in range(max(match.start(), 4), min(match.start() + 5, match.end())):
            size = struct.unpack_from("<i", raw, start - 4)[0]
            if 1 < size <= 120 and (text := raw[start:start + size].decode("utf8", "replace")) in known:
                return text
    return None


def rotate(q, v):
    x, y, z, w = q.x, q.y, q.z, q.w
    tx, ty, tz = 2 * (y * v[2] - z * v[1]), 2 * (z * v[0] - x * v[2]), 2 * (x * v[1] - y * v[0])
    return v[0] + w * tx + y * tz - z * ty, v[1] + w * ty + z * tx - x * tz, v[2] + w * tz + x * ty - y * tx


def world_position(scene, transform_id, cache):
    point = (0.0, 0.0, 0.0)
    while transform_id:
        if transform_id not in scene.objects:
            return None
        transform = cache.get(transform_id) or cache.setdefault(transform_id, scene.objects[transform_id].read())
        scale, local, father = transform.m_LocalScale, transform.m_LocalPosition, transform.m_Father
        if father.m_FileID != 0:
            return None
        point = rotate(transform.m_LocalRotation, (point[0] * scale.x, point[1] * scale.y, point[2] * scale.z))
        point = (point[0] + local.x, point[1] + local.y, point[2] + local.z)
        transform_id = father.m_PathID
    return tuple(round(v, 2) for v in point)


def read_scene(job):
    """Returns (file name, {Id: position}, {Id: position in the bots' patrol data})"""
    path, known = job
    data = path.read_bytes()
    if not any(text.decode() in known for text in TEXT.findall(data)):
        return path.name, {}, {}
    scene = next(iter(UnityPy.load(data).files.values()))
    cache, found, patrol = {}, {}, {}
    for obj in scene.objects.values():
        if obj.type != ClassIDType.MonoBehaviour:
            continue
        raw = obj.get_raw_data()
        if raw.count(b"container_") > 15:
            patrol.update(patrol_positions(raw))
            continue
        container = find_id(raw, known)
        file_id, owner = struct.unpack_from("<iq", raw, 0)
        if container is None or file_id != 0 or owner not in scene.objects:
            continue
        game_object = scene.objects[owner].read()
        # Shooting range targets and bot seats reuse container Ids
        if game_object.m_Name.startswith(("INTERACTIVE_Shootable", "Sit ", "AIPatrolsData")):
            continue
        for component in game_object.m_Component:
            pointer = getattr(component, "component", component)
            target = scene.objects.get(pointer.m_PathID) if pointer.m_FileID == 0 else None
            if target is not None and target.type == ClassIDType.Transform:
                position = world_position(scene, pointer.m_PathID, cache)
                if position:
                    found[container] = position
                break
    return path.name, found, patrol


def patrol_positions(raw):
    result = {}
    for match in re.finditer(rb"container_[A-Za-z0-9_]+", raw):
        size = struct.unpack_from("<i", raw, match.start() - 4)[0]
        end = match.start() + size
        end += -end % 4
        if 10 < size < 120 and end + 28 <= len(raw):
            result[raw[match.start():match.start() + size].decode()] = struct.unpack_from("<fff", raw, end + 16)
    return result


def match_map(ids, scenes, main):
    """Takes the map's own scenes first, then side scenes for what is left, as long as they agree and lie on the map"""
    own = sorted((f for f, found in scenes.items()
                  if len(ids & found.keys()) >= 5 and (len(ids & found.keys()) > .5 * len(ids) or len(ids & found.keys()) > .9 * len(found))),
                 key=lambda f: (f != main, -len(ids & scenes[f].keys())))
    points = {}
    for name in own:
        for container in ids & scenes[name].keys():
            points.setdefault(container, scenes[name][container])
    if not points:
        return points
    low, high = ([pick(p[axis] for p in points.values()) for axis in range(3)] for pick in (min, max))
    for container in ids - points.keys():
        found = {scene[container] for scene in scenes.values() if container in scene}
        if len(found) == 1 and all(a - 50 <= v <= b + 50 for v, a, b in zip(next(iter(found)), low, high)):
            points[container] = found.pop()
    return points


def main():
    game = Path(sys.argv[1])
    maps = container_ids(game)
    known = frozenset().union(*maps.values())
    levels = sorted((p for p in (game / "EscapeFromTarkov_Data").iterdir() if re.fullmatch(r"level\d+", p.name)),
                    key=lambda p: -p.stat().st_size)
    scenes, patrols = {}, {}
    with ProcessPoolExecutor(4) as pool:
        for name, found, patrol in pool.map(read_scene, ((p, known) for p in levels)):
            if found:
                scenes[name] = found
            if patrol:
                patrols[name] = patrol
    largest = {m: max(scenes, key=lambda f: len(ids & scenes[f].keys())) for m, ids in maps.items()}
    result = {m: match_map(ids, scenes, largest[SCENE_OF.get(m, m)]) for m, ids in maps.items()}
    for name, points in result.items():
        print(f"{name:17}{len(points):5} of {len(maps[name]):5}  {sorted(maps[name] - points.keys())}")
    for name, patrol in sorted(patrols.items()):
        best = max(result, key=lambda m: sum(math.dist(result[m][i], p) < 1 for i, p in patrol.items() if i in result[m]))
        far = [i for i, p in patrol.items() if i in result[best] and math.dist(result[best][i], p) >= 1]
        print(f"patrol data {name}: {best}, {len(patrol.keys() & result[best].keys())} checked, over 1 m apart: {far}")
    compact = {m: dict(sorted(points.items())) for m, points in result.items()}
    OUTPUT.write_text(json.dumps({"source": SOURCE, "maps": compact}, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")


if __name__ == "__main__":
    main()
