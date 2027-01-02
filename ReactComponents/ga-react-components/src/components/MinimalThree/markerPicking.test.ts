// @vitest-environment node
import { describe, expect, test } from 'vitest';
import * as THREE from 'three';
import { InstrumentGeometryFactory as F } from './InstrumentGeometryFactory';
import { pickMarker, pointerToNdc } from './markerPicking';
import { createInstrumentConfig } from '../../types/InstrumentConfig';

const sphere = (x: number, y: number, z: number, radius: number, name: string) => {
  const mesh = new THREE.Mesh(new THREE.SphereGeometry(radius, 16, 16), new THREE.MeshBasicMaterial());
  mesh.position.set(x, y, z);
  mesh.userData = { name };
  mesh.updateMatrixWorld(true);
  return mesh;
};
const plate = (y: number, material = new THREE.MeshBasicMaterial({ side: THREE.DoubleSide })) => {
  const mesh = new THREE.Mesh(new THREE.BoxGeometry(1, 0.01, 1), material);
  mesh.position.y = y;
  mesh.updateMatrixWorld(true);
  return mesh;
};
const cameraAt = (x: number, y: number, z: number, aspect = 3) => {
  const camera = new THREE.PerspectiveCamera(45, aspect, 0.1, 1000);
  camera.position.set(x, y, z);
  camera.lookAt(0, 0, 0);
  camera.updateMatrixWorld(true);
  return camera;
};
/** The pointer over a world point. */
const over = (camera: THREE.Camera, x: number, y: number, z: number) => {
  const p = new THREE.Vector3(x, y, z).project(camera);
  return new THREE.Vector2(p.x, p.y);
};
const nameOf = (hit: THREE.Object3D | null) => (hit ? (hit.userData.name as string) : null);

const CASES = [
  ['Guitar', 'E2 A2 D3 G3 B3 E4'],
  ['BassGuitar', 'E1 A1 D2 G2'],
  ['Ukulele', 'G4 C4 E4 A4'],
  ['Banjo', 'G4 D3 G3 B3 D4'],
].flatMap(([family, tuning]) =>
  [false, true].flatMap((leftHanded) =>
    [[900, 300], [2400, 800]].map(([width, height]) =>
      [`${family} ${leftHanded ? 'left' : 'right'} ${width}x${height}`, family, tuning, leftHanded, width, height] as const)));

describe('markers side by side', () => {
  test.each(CASES)('%s: the nearest centre wins between two strings', (_name, family, tuning, leftHanded, width, height) => {
    const c = createInstrumentConfig(family, 'Test', tuning, family);
    const camera = cameraAt(0, 0.5, c.scaleLength * 0.001 * 0.8, width / height);
    const markers = c.tuning.flatMap((_, string) => [0, 1, 3, 5].map((fret) => {
      const { x, y, z } = F.calculateMarkerPosition(c, string, fret, leftHanded);
      return { string, fret, mesh: sphere(x, y, z, string === 0 ? 0.008 : 0.006, `${string}:${fret}`) };
    }));
    const meshes = markers.map((m) => m.mesh);
    const wrong: string[] = [];
    for (const { string, fret, mesh } of markers) {
      const here = mesh.position;
      if (nameOf(pickMarker(meshes, null, camera, over(camera, here.x, here.y, here.z))) !== `${string}:${fret}`) wrong.push(`${string}:${fret} centre`);
      const next = markers.find((m) => m.string === string + 1 && m.fret === fret);
      if (!next) continue;
      // 45 % and 55 % of the way to the next string.
      for (const [t, want] of [[0.45, string], [0.55, string + 1]]) {
        const x = here.x + (next.mesh.position.x - here.x) * t;
        const got = nameOf(pickMarker(meshes, null, camera, over(camera, x, here.y, here.z)));
        // Where markers do not overlap there is a gap, and a gap is not a marker.
        const covered = markers.some((m) => m.fret === fret && Math.abs(m.mesh.position.x - x) < (m.string === 0 ? 0.0075 : 0.0055)
          && m.string === want);
        if (covered && got !== `${want}:${fret}`) wrong.push(`${want}:${fret} got ${got}`);
      }
    }
    expect(wrong).toEqual([]);
  });

  test('a larger marker does not take the clicks of its neighbour', () => {
    const camera = cameraAt(0, 1, 0);
    const markers = [sphere(0, 0, 0, 0.008, 'large'), sphere(0.0064, 0, 0, 0.006, 'small')];
    expect(nameOf(pickMarker(markers, null, camera, over(camera, 0.004, 0, 0)))).toEqual('small');
    expect(nameOf(pickMarker(markers, null, camera, over(camera, 0.002, 0, 0)))).toEqual('large');
  });

  test('distance is measured on screen, not in stretched device coordinates', () => {
    // 4 mm along the neck is nearer than 5 mm across, although a 3:1 canvas squeezes X.
    const camera = cameraAt(0, 1, 0.0001);
    const markers = [sphere(0.005, 0, 0, 0.008, 'across'), sphere(0, 0, 0.004, 0.008, 'along')];
    expect(nameOf(pickMarker(markers, null, camera, over(camera, 0, 0, 0)))).toEqual('along');
  });
});

describe('ties', () => {
  test('two markers on the same line of sight: the one in front, whatever the order', () => {
    const camera = cameraAt(0, 1, 0);
    const [front, back] = [sphere(0, 0.1, 0, 0.006, 'front'), sphere(0, 0, 0, 0.02, 'back')];
    expect(nameOf(pickMarker([front, back], null, camera, over(camera, 0, 0, 0)))).toEqual('front');
    expect(nameOf(pickMarker([back, front], null, camera, over(camera, 0, 0, 0)))).toEqual('front');
  });

  test('two markers in the same place: always the first one given', () => {
    const camera = cameraAt(0, 1, 0);
    const markers = [sphere(0, 0, 0, 0.006, 'first'), sphere(0, 0, 0, 0.006, 'second')];
    for (let i = 0; i < 5; i++) expect(nameOf(pickMarker(markers, null, camera, over(camera, 0.001, 0, 0)))).toEqual('first');
  });
});

describe('visibility', () => {
  const above = cameraAt(0, 1, 0.0001);

  test('an opaque part in front hides the marker; behind it does not', () => {
    const marker = sphere(0, 0, 0, 0.006, 'm');
    expect(nameOf(pickMarker([marker], plate(0.05), above, over(above, 0, 0, 0)))).toEqual(null);
    expect(nameOf(pickMarker([marker], plate(-0.05), above, over(above, 0, 0, 0)))).toEqual('m');
  });

  test('from under the neck the board hides the marker, also in the mirrored left-handed group', () => {
    const under = cameraAt(0, -1, 0.0001);
    for (const mirror of [1, -1]) {
      const group = new THREE.Group();
      group.add(plate(-0.005, new THREE.MeshBasicMaterial()));
      group.scale.x = mirror;
      group.updateMatrixWorld(true);
      const marker = sphere(0.1, 0.01, 0, 0.006, 'm');
      expect(nameOf(pickMarker([marker], group, under, over(under, 0.1, 0.01, 0)))).toEqual(null);
      expect(nameOf(pickMarker([marker], group, above, over(above, 0.1, 0.01, 0)))).toEqual('m');
    }
  });

  test('a transparent or hidden part does not hide the marker', () => {
    const marker = sphere(0, 0, 0, 0.006, 'm');
    const hidden = plate(0.05);
    hidden.visible = false;
    expect(nameOf(pickMarker([marker], plate(0.05, new THREE.MeshBasicMaterial({ transparent: true, opacity: 0.15 })), above, over(above, 0, 0, 0)))).toEqual('m');
    expect(nameOf(pickMarker([marker], hidden, above, over(above, 0, 0, 0)))).toEqual('m');
  });

  test('a marker that is not drawn cannot be picked', () => {
    const markers = [sphere(0, 0, 0, 0.006, 'hidden'), sphere(0.004, 0, 0, 0.006, 'shown')];
    markers[0].visible = false;
    expect(nameOf(pickMarker(markers, null, above, over(above, 0, 0, 0)))).toEqual('shown');
    const group = new THREE.Group();
    group.add(markers[1]);
    group.visible = false;
    expect(nameOf(pickMarker(markers, null, above, over(above, 0, 0, 0)))).toEqual(null);
  });

  test('a marker wholly covered by another one cannot be picked', () => {
    const markers = [sphere(0.003, 0, 0, 0.004, 'covered'), sphere(0, 0.05, 0, 0.012, 'cover')];
    expect(nameOf(pickMarker(markers, null, above, over(above, 0.003, 0, 0)))).toEqual('cover');
  });
});

describe('negative clicks', () => {
  test('beside a marker, and with no marker at all, nothing is picked', () => {
    const camera = cameraAt(0, 1, 0.0001);
    const marker = sphere(0, 0, 0, 0.006, 'm');
    for (const [x, z] of [[0.007, 0], [-0.007, 0], [0, 0.007], [0, -0.007], [0.3, 0.1]]) {
      expect(nameOf(pickMarker([marker], null, camera, over(camera, x, 0, z)))).toEqual(null);
    }
    expect(nameOf(pickMarker([], null, camera, over(camera, 0, 0, 0)))).toEqual(null);
  });
});

describe('pointer coordinates', () => {
  // Vitest runs this file without a DOM.
  const border = (width: string) => {
    globalThis.getComputedStyle = (() => ({ borderLeftWidth: width, borderRightWidth: width, borderTopWidth: width, borderBottomWidth: width })) as unknown as typeof getComputedStyle;
  };

  // A 900x300 canvas with a 1 px border, drawn at (10, 20), as the component styles it.
  const canvas = (scale = 1) => ({
    clientLeft: 1, clientTop: 1, clientWidth: 900, clientHeight: 300, offsetWidth: 902, offsetHeight: 302,
    getBoundingClientRect: () => ({ left: 10, top: 20, width: 902 * scale, height: 302 * scale }),
  }) as unknown as HTMLCanvasElement;

  test.each([
    ['top left', 0, 0, -1, 1], ['centre', 450, 150, 0, 0], ['bottom right', 900, 300, 1, -1], ['quarter', 225, 75, -0.5, 0.5],
  ] as const)('%s of the drawing, inside the border', (_name, x, y, ndcX, ndcY) => {
    border('1px');
    for (const scale of [1, 0.5]) {
      const p = pointerToNdc(canvas(scale), { clientX: 10 + (1 + x) * scale, clientY: 20 + (1 + y) * scale });
      expect(p.x).toBeCloseTo(ndcX, 9);
      expect(p.y).toBeCloseTo(ndcY, 9);
    }
  });

  test('CSS zoom: the border is a fraction of a pixel, and the integer sizes are rounded', () => {
    // Measured in Chromium: 1200x400 canvas, 1 px border, zoom 0.75. The drawing spans 28.75 to 928.75.
    border('1.33333px');
    const zoomed = {
      clientLeft: 1, clientTop: 1, clientWidth: 1200, clientHeight: 400, offsetWidth: 1203, offsetHeight: 403,
      getBoundingClientRect: () => ({ left: 27.75, top: 39.75, width: 902, height: 302 }),
    } as unknown as HTMLCanvasElement;
    const topLeft = pointerToNdc(zoomed, { clientX: 28.75, clientY: 40.75 });
    const bottomRight = pointerToNdc(zoomed, { clientX: 928.75, clientY: 340.75 });
    expect(topLeft.x).toBeCloseTo(-1, 4);
    expect(topLeft.y).toBeCloseTo(1, 4);
    expect(bottomRight.x).toBeCloseTo(1, 4);
    expect(bottomRight.y).toBeCloseTo(-1, 4);
  });
});
