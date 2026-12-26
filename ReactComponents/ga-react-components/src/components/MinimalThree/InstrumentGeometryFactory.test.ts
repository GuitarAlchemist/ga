// @vitest-environment node
import { describe, expect, test } from 'vitest';
import * as THREE from 'three';
import { InstrumentGeometryFactory as F } from './InstrumentGeometryFactory';
import { createInstrumentConfig, type InstrumentConfig } from '../../types/InstrumentConfig';

// Instrument frame: nut at z = 0, bridge at +z, playing face at y = 0, tuning index 0 at -x.
const INSTRUMENTS = [
  ['Guitar', 'E2 A2 D3 G3 B3 E4'],
  ['BassGuitar', 'E1 A1 D2 G2'],
  ['Ukulele', 'G4 C4 E4 A4'],
  ['Banjo', 'G4 D3 G3 B3 D4'],
  ['Mandolin', 'G3 G3 D4 D4 A4 A4 E5 E5'],
  ['BaritoneGuitar', 'B1 E2 A2 D3 F#3 B3'],
  ['OctaveGuitar', 'E3 A3 D4 G4 B4 E5'],
].map(([family, tuning]) => createInstrumentConfig(family, 'Test', tuning, family));

const mm = (geometry: THREE.BufferGeometry) => {
  geometry.computeBoundingBox();
  const { min, max } = geometry.boundingBox!;
  return {
    min: min.clone().divideScalar(F.MM_TO_UNITS),
    max: max.clone().divideScalar(F.MM_TO_UNITS),
  };
};
const centre = (geometry: THREE.BufferGeometry, axis: 'x' | 'z') => {
  const { min, max } = mm(geometry);
  return (min[axis] + max[axis]) / 2;
};

/** Written out here so that the factory's own formula is checked too. */
const fretAt = (c: InstrumentConfig, fret: number) => c.scaleLength * (1 - 2 ** (-fret / 12));

describe.each(INSTRUMENTS.map((c) => [c.family, c] as const))('%s geometry', (_family, c) => {
  const lastFret = fretAt(c, c.fretCount);

  test('the fretboard runs from the nut to past the last fret, face up', () => {
    const board = mm(F.createFretboard(c));
    expect(board.min.z).toBeCloseTo(-2, 2);
    expect(board.max.z).toBeCloseTo(lastFret + 5, 2);
    expect(board.max.y).toBeCloseTo(0, 2);
    F.createFrets(c).forEach((wire, i) => {
      expect(centre(wire, 'z')).toBeCloseTo(fretAt(c, i + 1), 2);
      expect(mm(wire).max.z).toBeLessThan(board.max.z);
    });
  });

  test('the neck and the body lie under the fretboard, and the body carries the bridge', () => {
    const board = mm(F.createFretboard(c));
    const neck = mm(F.createNeckBack(c));
    const body = mm(F.createTruncatedBody(c));
    expect(neck.max.y).toBeCloseTo(board.min.y, 2);
    expect(neck.min.z).toBeCloseTo(board.min.z, 2);
    expect(neck.max.z).toBeCloseTo(board.max.z, 2);
    expect(centre(F.createNeckBack(c), 'x')).toBeCloseTo(0, 2);
    expect(body.max.y).toBeCloseTo(board.min.y, 2);
    expect(Math.abs(body.min.z - board.max.z)).toBeLessThan(2.01);
    expect(body.max.z).toBeGreaterThan(c.scaleLength);
  });

  test('the headstock lies flat behind the nut and the pegs stand on it', () => {
    const head = mm(F.createHeadstock(c));
    expect(head.max.z).toBeCloseTo(-2, 2);
    expect(head.max.y).toBeCloseTo(-2, 2);
    expect(head.max.y - head.min.y).toBeLessThan(head.max.z - head.min.z);
    const pegs = F.createTuningPegs(c).map(mm);
    expect(pegs).toHaveLength(c.tuning.length);
    for (const peg of pegs) {
      expect(peg.min.y).toBeCloseTo(head.max.y, 2);
      expect(peg.min.z).toBeGreaterThan(head.min.z);
      expect(peg.max.z).toBeLessThan(head.max.z);
    }
  });

  test('inlays are flat dots below the fret tops', () => {
    const fretTop = mm(F.createFrets(c)[0]).max.y;
    for (const inlay of F.createInlays(c).map(mm)) {
      expect(inlay.max.y).toBeLessThan(fretTop);
      expect(inlay.max.y - inlay.min.y).toBeLessThan(1.01);
      expect(inlay.max.z - inlay.min.z).toBeGreaterThan(5);
    }
  });

  test('strings run from the nut to the bridge and clear every fret', () => {
    const strings = F.createStrings(c);
    const frets = F.createFrets(c);
    const fretTop = mm(frets[0]).max.y;
    const zone = mm(F.createStrummingZone(c));
    const ray = new THREE.Raycaster();
    expect(strings).toHaveLength(c.tuning.length);
    strings.forEach((string) => {
      const { min, max } = mm(string);
      expect(min.z).toBeCloseTo(0, 2);
      expect(max.z).toBeCloseTo(c.scaleLength, 2);
      expect(zone.min.y).toBeGreaterThan(max.y);
      const mesh = new THREE.Mesh(string);
      for (const wire of frets) {
        // Look up from below: the first hit is the underside of the string.
        const from = new THREE.Vector3(centre(string, 'x'), -50, centre(wire, 'z')).multiplyScalar(F.MM_TO_UNITS);
        ray.set(from, new THREE.Vector3(0, 1, 0));
        const [hit] = ray.intersectObject(mesh);
        expect(hit).toBeDefined();
        expect(hit.point.y / F.MM_TO_UNITS - fretTop).toBeGreaterThan(0.45);
      }
    });
  });

  test.each([['right', false], ['left', true]] as const)('%s-handed markers sit on their string, behind their fret', (_hand, leftHanded) => {
    const strings = F.createStrings(c).map((string) => centre(string, 'x') * (leftHanded ? -1 : 1));
    c.tuning.forEach((_pitch, tuningIndex) => {
      for (let fret = 0; fret <= c.fretCount; fret++) {
        const at = F.calculateMarkerPosition(c, tuningIndex, fret, leftHanded).divideScalar(F.MM_TO_UNITS);
        expect(at.x).toBeCloseTo(strings[tuningIndex], 2);
        if (fret === 0) {
          expect(at.z).toBeCloseTo(0, 2);
        } else {
          expect(at.z).toBeGreaterThan(fretAt(c, fret - 1));
          expect(at.z).toBeLessThan(fretAt(c, fret));
        }
      }
    });
  });
});

test('strings are laid out in tuning-array order, never by pitch', () => {
  // Same string count and body, re-entrant or not: the layout must not move.
  const layout = (tuning: string) => {
    const c = createInstrumentConfig('Ukulele', 'Test', tuning, 'Ukulele');
    return c.tuning.map((_pitch, i) => F.calculateMarkerPosition(c, i, 2, false).x);
  };
  const reentrant = layout('G4 C4 E4 A4');
  expect(reentrant).toEqual(layout('G3 C4 E4 A4'));
  expect(reentrant).toEqual([...reentrant].sort((a, b) => a - b));
});
