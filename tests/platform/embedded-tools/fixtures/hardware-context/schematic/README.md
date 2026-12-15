# Synthetic E17 schematic fixture

The separate synthetic parser fixture mapping.kicad_sch (SHA-256 a379daabd5600ba2e01e1b623ab794247a3d5f57a1fc4828d7584a54980751fc) maps U1 unit 1 pin 1 to the input on line 5 and label SCL. Its short IDs and negative variants are for offline parser checks only. It has no KiCad export or hardware validation.

The synthetic KiCad 9.0 root schematic embeds a two-pin, two-unit symbol, repeated U1 instances, wires, a junction, labels, a hierarchical sheet pin and a deliberately missing-library X1. The child matches the hierarchical label and has a same-named local label scoped to that sheet.

On 2026-12-15 KiCad CLI 10.0.9 exported root.net (version E) and reported 5 errors, 12 warnings and 4 ignored checks. The exported bytes include the export time and path. SHA-256 values for that run follow.

- root.kicad_sch 7a9bed89dd1f77b2cf275e4e1624ff62f5758d3e7977feebda4757c2c4368dc1
- child.kicad_sch 431048fce61a7384e6a997d3746e0cdb70d7c772305715a2cc99ad7c9f4d68ab
- root.net 5cd9d5b81aa59cc87800043660eba4fd8246351508e31bcc6c9fbf44b517eb6b

`truth.json` is an unverified human-authored oracle to be reconciled after parser implementation. It records intended UUID/sheet/component/pin/net/edge relations and deliberately unresolved objects. `malformed.kicad_sch` and `oversized.txt` exercise fail-closed input handling. No real user design or copied third-party source is included.
