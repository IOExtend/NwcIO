(async () => {
  "use strict";

  const loading = document.getElementById("ioviewer-message");
  loading.hidden = false;
  loading.setAttribute("role", "status");
  loading.textContent = "Opening model…";

  const alphabet = "!#$%()*+,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|";
  const digits = new Uint8Array(128);
  for (let i = 0; i < alphabet.length; i++) digits[alphabet.charCodeAt(i)] = i;

  function unpack(name, release = false) {
    const packets = document.querySelectorAll('script[data-nwcio="' + name + '"]');
    if (!packets.length) return null;
    const buffers = [];
    for (const packet of packets) {
      const text = packet.textContent;
      const bytes = new Uint8Array(text.length / 5 * 4);
      for (let i = 0, j = 0; i < text.length; i += 5, j += 4) {
        const value = (((digits[text.charCodeAt(i)] * 85 + digits[text.charCodeAt(i + 1)]) * 85
          + digits[text.charCodeAt(i + 2)]) * 85 + digits[text.charCodeAt(i + 3)]) * 85
          + digits[text.charCodeAt(i + 4)];
        bytes[j] = value >>> 24;
        bytes[j + 1] = value >>> 16;
        bytes[j + 2] = value >>> 8;
        bytes[j + 3] = value;
      }
      buffers.push(bytes.subarray(0, Number(packet.dataset.bytes)));
      if (release) packet.remove();
    }
    return new Response(new Blob(buffers).stream().pipeThrough(new DecompressionStream("gzip")));
  }

  // IOViewer format 3 writes elements as flat records. Parsing this array in batches
  // avoids the JS string size limit even for a large federation.
  async function readMetadata(response) {
    const startMarker = ',"elements":[';
    const nextRecord = '},{"id":';
    const elements = [];
    let prefix = [], suffix = "", carry = "", started = false, ended = false;
    for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
      if (ended) {
        suffix += chunk;
        continue;
      }
      carry += chunk;
      if (!started) {
        const start = carry.indexOf(startMarker);
        if (start < 0) {
          if (carry.length > startMarker.length) {
            prefix.push(carry.slice(0, -startMarker.length));
            carry = carry.slice(-startMarker.length);
          }
          continue;
        }
        prefix.push(carry.slice(0, start));
        carry = carry.slice(start + startMarker.length);
        started = true;
      }

      const end = carry.search(/\],"(?:sections|viewpoints|grids|linkedFiles|clashTests)"/);
      const split = end >= 0 ? end : carry.lastIndexOf(nextRecord) + 1;
      if (split <= 0 && end < 0) continue;
      for (const element of JSON.parse("[" + carry.slice(0, split) + "]")) elements.push(element);
      if (end >= 0) {
        suffix = carry.slice(end + 1);
        ended = true;
      }
      carry = carry.slice(split + 1);
    }
    if (!ended) throw new Error("Incomplete viewer metadata.");
    const metadata = JSON.parse(prefix.join("") + suffix);
    metadata.elements = elements;
    return metadata;
  }

  const cache = new Map();
  const blockSize = 4096;
  async function propertyBlock(kind, id) {
    const key = kind + "-" + Math.floor(id / blockSize);
    if (cache.has(key)) return cache.get(key);
    const packet = unpack(key);
    if (!packet) return null;
    const pending = packet.json().catch(error => { cache.delete(key); throw error; });
    if (cache.size >= 16) cache.delete(cache.keys().next().value);
    cache.set(key, pending);
    return pending;
  }

  async function properties(id, signal) {
    const element = await propertyBlock("elements", id);
    const setIds = element?.[id];
    if (!setIds || signal?.aborted) return null;
    const groups = Object.create(null);
    for (const setId of new Set(setIds)) {
      if (signal?.aborted) return null;
      const set = (await propertyBlock("sets", setId))?.[setId];
      if (!set) continue;
      const [name, rows] = set;
      const group = groups[name] ??= Object.create(null);
      for (const [label, value] of rows) {
        let key = label;
        for (let n = 2; Object.hasOwn(group, key); n++) key = label + " (" + n + ")";
        group[key] = value;
      }
    }
    return { properties: groups };
  }

  function useAutomaticDetail(view) {
    const detail = view.motionDetail;
    const begin = detail.begin.bind(detail);
    const button = document.createElement("button");
    button.type = "button";
    button.textContent = "Auto detail";
    button.title = "Switch between automatic and full rendering detail";
    button.setAttribute("aria-pressed", "true");
    button.style.cssText = "position:fixed;right:12px;bottom:42px;z-index:1000;padding:6px 9px;border:1px solid #56606a;border-radius:6px;background:#242a31;color:#f3f4f6;cursor:pointer";
    let automatic = true;
    detail.begin = (camera, height, now) => {
      if (automatic) detail.budget = Math.min(detail.budget, 5e6);
      begin(camera, height, now);
      if (automatic && detail.minPixels === 0) {
        detail.minPixels = view.scene.detailThreshold(camera, height, detail.budget, false);
        view.scene.setDetail(detail.minPixels, height);
      }
    };
    button.addEventListener("click", () => {
      automatic = !automatic;
      button.textContent = automatic ? "Auto detail" : "Full detail";
      button.setAttribute("aria-pressed", String(automatic));
      detail._requestRender();
    });
    document.body.append(button);
  }

  function applyAppearance(scene, appearance) {
    const previous = scene.nwcAlpha ?? new Map();
    const previousColors = scene.nwcColors ?? [];
    const previousBuckets = scene.nwcBlend ?? new Set();
    scene.nwcAlpha = new Map();
    scene.nwcBlend = new Set();
    scene.nwcColors = [];
    const colors = new Map();
    for (const [element, color, opacity] of appearance) {
      scene.nwcColors.push(element);
      if (!colors.has(color)) colors.set(color, []);
      colors.get(color).push(element);
      for (const instance of scene.instancesOf(element)) {
        scene.nwcAlpha.set(instance, Math.round(opacity * 252) + 1);
        const bucket = scene._buckets[scene._bucketOf[instance]];
        if (bucket && (opacity < 1 || bucket.opacity < 1)) scene.nwcBlend.add(bucket);
      }
    }
    for (const bucket of new Set([...previousBuckets, ...scene.nwcBlend])) scene._applyOpacity(bucket);
    for (const instance of new Set([...previous.keys(), ...scene.nwcAlpha.keys()])) scene._draw(instance);
    if (previousColors.length) scene.setTint(previousColors, null);
    for (const [color, elements] of colors) scene.setTint(elements, color);
  }

  try {
    const binary = document.createElement("script");
    binary.type = "application/octet-stream";
    binary.id = "ioviewer-bin";
    // A model without geometry writes no binary packet; the viewer then reads an empty payload.
    const binaryPacket = unpack("bin", true);
    binary.nwcioBytes = binaryPacket ? new Uint8Array(await binaryPacket.arrayBuffer()) : new Uint8Array(0);
    document.body.append(binary);
    const meta = await readMetadata(unpack("meta", true));
    const viewOptics = unpack("view-optics", true);
    const hiddenBlock = unpack("initial-hidden", true);
    let elementIndices;
    function elementIndex(id) {
      if (!elementIndices) {
        elementIndices = new Map();
        for (let i = 0; i < meta.elements.length; i++) elementIndices.set(meta.elements[i].id, i);
      }
      return elementIndices.get(id);
    }
    function indices(ids) {
      return ids.map(elementIndex).filter(Number.isInteger);
    }
    if (viewOptics) {
      const optics = await viewOptics.json();
      if (optics.length !== meta.viewpoints.length) throw new Error("Incomplete saved-view optics.");
      const origin = meta.rtcOffset ?? [0, 0, 0];
      for (let i = 0; i < optics.length; i++) {
        const { sections, hiddenIds, hiddenModelId, lastHiddenModelId, appearance, near, far, ...camera } = optics[i];
        const view = meta.viewpoints[i];
        Object.assign(view.camera, camera);
        if (near != null && far != null) {
          view.camera.near = near;
          view.camera.far = far;
        }
        if (sections) {
          for (const plane of sections.planes) {
            plane.offset -= plane.normal.reduce((sum, component, axis) => sum + component * origin[axis], 0);
          }
          if (sections.box) {
            for (const bound of [sections.box.min, sections.box.max]) {
              for (let axis = 0; axis < 3; axis++) bound[axis] -= origin[axis];
            }
          }
          view.sections = sections;
        }
        if (hiddenIds) view.nwcHidden = { ids: indices(hiddenIds), modelId: hiddenModelId, lastModelId: lastHiddenModelId };
        if (appearance) view.nwcAppearance = appearance.flatMap(([id, color, opacity]) => {
          const index = elementIndex(id);
          return index === undefined ? [] : [[index, color, opacity]];
        });
      }
    }
    const initiallyHidden = hiddenBlock ? indices(await hiddenBlock.json()) : [];
    function applyHidden(scene, { ids, modelId, lastModelId }) {
      const elements = scene._meta?.elements ?? meta.elements;
      const defaultModelId = meta.models?.[0]?.id ?? null;
      const sourceModel = modelId ?? (ids.length
        ? (elements[ids[0]]?.modelId ?? defaultModelId)
        : (meta.models?.length === 1 ? defaultModelId : null));
      const hidden = scene._userHidden;
      if (sourceModel == null || !hidden) return;
      const lastSourceModel = lastModelId ?? sourceModel;
      const merged = [];
      for (let i = 0; i < hidden.length; i++) {
        if (!hidden[i]) continue;
        const elementModel = elements[i]?.modelId ?? defaultModelId;
        if (elementModel < sourceModel || elementModel > lastSourceModel) merged.push(i);
      }
      for (const index of ids) merged.push(index);
      scene.setHiddenElements(merged);
    }
    function applyInitialVisibility(scene) {
      if (initiallyHidden.length) scene.setHiddenElements(initiallyHidden);
    }
    window.nwcioViewerData = { meta, properties, applyAppearance, applyHidden, applyInitialVisibility };
    const source = document.getElementById("nwcio-viewer");
    const script = document.createElement("script");
    script.textContent = source.textContent;
    source.remove();
    loading.hidden = true;
    document.body.append(script);
    if (window.__ioviewer && document.getElementById("nwcio-auto-detail")) {
      useAutomaticDetail(window.__ioviewer);
    }
  } catch (error) {
    loading.hidden = false;
    loading.setAttribute("role", "alert");
    loading.textContent = "Could not open the model: " + error.message;
    console.error(error);
  }
})();
