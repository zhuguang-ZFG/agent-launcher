import type { HardwarePinMapping } from "../../../contracts/src/hardware-context.ts";

const electricalTypes = new Set(["input", "output", "bidirectional", "tri_state", "passive", "free",
    "unspecified", "power_in", "power_out", "open_collector", "open_emitter", "no_connect"]);

export interface EmbeddedPin {
    unit: number;
    number: string;
    name?: string;
    electricalType: string;
    line: number;
    point: { x: number; y: number };
    hidden: boolean;
}

/** Index one embedded symbol. Unit zero is common. Preserve collisions even for identical names. */
export function indexEmbeddedPins(pins: EmbeddedPin[], libraryDigest: string) {
    const units = new Map<number, Map<string, EmbeddedPin | null>>();
    for (const pin of pins) {
        let entries = units.get(pin.unit);
        if (!entries) units.set(pin.unit, entries = new Map());
        entries.set(pin.number, entries.has(pin.number) ? null : pin);
    }
    return {
        count(unit: number) {
            return (units.get(unit)?.size ?? 0) + (units.get(0)?.size ?? 0);
        },
        resolve(unit: number, number: string) {
            const shared = units.get(0)?.get(number);
            const local = units.get(unit)?.get(number);
            if (shared !== undefined && local !== undefined) return { reason: "ambiguous-library-pin" };
            const pin = local === undefined ? shared : local;
            if (pin === null) return { reason: "ambiguous-library-pin" };
            if (!pin) return { reason: "missing-library-pin" };
            if (pin.hidden) return { reason: "hidden-library-pin" };
            if (!electricalTypes.has(pin.electricalType)) return { reason: "unsupported-pin-type" };
            const mapping: HardwarePinMapping = { version: "kicad-embedded/1", libraryDigest, unit: pin.unit, line: pin.line };
            return { pin, mapping };
        },
    };
}
