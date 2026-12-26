import * as THREE from 'three';

/** Pointer position in the camera's normalized coordinates. The border is not part of the drawing. */
export function pointerToNdc(canvas: HTMLCanvasElement, event: { clientX: number; clientY: number }): THREE.Vector2 {
  const rect = canvas.getBoundingClientRect();
  const style = getComputedStyle(canvas);
  // Fraction of the drawing's length. The rectangle follows CSS transforms and zoom; the border width does not.
  // It is read from the style because clientLeft and offsetWidth are rounded to whole pixels.
  const along = (offset: number, length: number, content: number, before: string, after: string) => {
    const [b, a] = [parseFloat(before), parseFloat(after)];
    const scale = length / (content + b + a);
    return (offset - b * scale) / (content * scale);
  };
  return new THREE.Vector2(
    along(event.clientX - rect.left, rect.width, canvas.clientWidth, style.borderLeftWidth, style.borderRightWidth) * 2 - 1,
    1 - along(event.clientY - rect.top, rect.height, canvas.clientHeight, style.borderTopWidth, style.borderBottomWidth) * 2
  );
}

const isDrawn = (object: THREE.Object3D | null): boolean =>
  object === null || (object.visible && isDrawn(object.parent));

const isOpaque = (object: THREE.Object3D): boolean => {
  const { material } = object as THREE.Mesh;
  return [material].flat().every((m) => !m.transparent);
};

/**
 * The marker under the pointer, or null.
 *
 * Neighbouring markers overlap, so the first one along the ray is often the wrong one. Among
 * the markers the pointer is on, the one whose centre is nearest to it on screen wins. On a
 * tie it is the one in front, then the first one given. A marker that is not drawn, or that
 * lies behind an opaque part of the instrument or wholly behind another marker, does not count.
 */
export function pickMarker(
  markers: THREE.Object3D[],
  instrument: THREE.Object3D | null,
  camera: THREE.PerspectiveCamera,
  pointer: THREE.Vector2
): THREE.Object3D | null {
  const raycaster = new THREE.Raycaster();
  raycaster.setFromCamera(pointer, camera);

  const hits = raycaster.intersectObjects(markers.filter(isDrawn), false);
  if (hits.length === 0) return null;

  const blocker = instrument && raycaster.intersectObject(instrument, true)
    .find(({ object }) => isDrawn(object) && isOpaque(object));

  // Screen units: half the canvas height is 1 on both axes.
  const candidates = hits
    .filter(({ distance }) => !blocker || distance < blocker.distance)
    .map(({ object }) => {
      const centre = object.getWorldPosition(new THREE.Vector3());
      const depth = -centre.clone().applyMatrix4(camera.matrixWorldInverse).z;
      const { x, y } = centre.project(camera);
      const { geometry } = object as THREE.Mesh;
      if (!geometry.boundingSphere) geometry.computeBoundingSphere();
      return {
        object,
        depth,
        order: markers.indexOf(object),
        x: x * camera.aspect,
        y,
        radius: (geometry.boundingSphere!.radius * camera.projectionMatrix.elements[5]) / depth,
        distance: Math.hypot((x - pointer.x) * camera.aspect, y - pointer.y),
      };
    });

  const TIE = 1e-9;
  const [best] = candidates
    .filter((a) => !candidates.some((b) =>
      b.depth < a.depth - TIE && Math.hypot(a.x - b.x, a.y - b.y) + a.radius <= b.radius))
    .sort((a, b) =>
      (Math.abs(a.distance - b.distance) > TIE && a.distance - b.distance)
      || (Math.abs(a.depth - b.depth) > TIE && a.depth - b.depth)
      || a.order - b.order);
  return best?.object ?? null;
}
