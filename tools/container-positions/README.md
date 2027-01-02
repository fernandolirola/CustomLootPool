# Container positions

SPT's `staticContainers.json` stores (0, 0, 0) for every container. The client reads
the position from the map scene, so the real positions only exist in the game files.
`extract.py` reads them from the scenes and writes `wwwroot/maps/container-positions.json`.

Requirements: Python 3.10+ and `pip install UnityPy "attrs>=23"`.

```
python extract.py <game folder>
```

The game folder is the one with `SPT_Runtime` and `EscapeFromTarkov_Data`. The script only
reads from it. Run it again when a game update adds or moves containers.

Each map takes positions from the scenes that hold most of its Ids, so generic Ids that
repeat in other scenes do not leak positions between maps. Ids left over are taken from
side scenes only when every scene agrees on the position and it lies on the map.

The output lists how many containers were found per map, then compares the result with the
container list in the bots' patrol data, which stores the positions separately.
