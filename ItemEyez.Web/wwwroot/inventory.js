// The desktop JSON backup and the API snapshot have the same fields.
// Desktop backups use PascalCase, while the API uses camelCase.
export const maxBytes = 10 * 1024 * 1024;
export const labels = { items: "item", containers: "container", rooms: "room" };

function requireValid(condition, message) {
  if (!condition) throw new Error(message);
}

function field(source, key) {
  const alternate = key[0].toUpperCase() + key.slice(1);
  return Object.hasOwn(source, key) ? source[key] : source[alternate];
}

function guid(value) {
  requireValid(typeof value === "string" &&
    /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(value) &&
    /[1-9a-f]/i.test(value), "The backup contains an invalid ID.");
  return value.toLowerCase();
}

function optionalText(value) {
  requireValid(value == null || (typeof value === "string" && value.length <= 65535),
    "Descriptions and categories must be text of at most 65,535 characters.");
  return value ?? null;
}

function parseRecord(kind, source) {
  const name = field(source, "name");
  requireValid(typeof name === "string" && name.trim() && name.length <= 255,
    "Each entry needs a name of 1 to 255 characters.");
  const record = { id: guid(field(source, "id")), name, description: optionalText(field(source, "description")) };
  if (kind === "rooms") {
    const parent = field(source, "parentRoomId");
    record.parentRoomId = parent == null ? null : guid(parent);
  } else if (kind === "items") {
    record.categories = optionalText(field(source, "categories"));
    const value = field(source, "value");
    requireValid(value == null || (Number.isFinite(value) &&
      Math.abs(value) <= 99999999.99 && Number(value.toFixed(2)) === value),
      "Item values must be between −99,999,999.99 and 99,999,999.99 with at most two decimals.");
    record.value = value ?? null;
  }
  return record;
}

function verifyHierarchy(records, parentById) {
  const checked = new Set();
  for (const { id } of records) {
    const path = new Set();
    let cursor = id;
    while (cursor && !checked.has(cursor)) {
      requireValid(!path.has(cursor), "A room or container cannot be inside itself.");
      path.add(cursor);
      cursor = parentById.get(cursor);
    }
    for (const visited of path) checked.add(visited);
  }
}

export function readInventory(data) {
  requireValid(data && typeof data === "object", "Choose an ItemEyez JSON backup.");
  const inventory = {};
  const ids = new Set();
  for (const kind of Object.keys(labels)) {
    const records = field(data, kind);
    requireValid(Array.isArray(records), "A backup must include items, rooms and containers.");
    inventory[kind] = records.map(source => {
      requireValid(source && typeof source === "object", "The backup contains an invalid entry.");
      const record = parseRecord(kind, source);
      requireValid(!ids.has(record.id), "Each entry must have a unique ID.");
      ids.add(record.id);
      return record;
    });
  }

  const rooms = new Set(inventory.rooms.map(r => r.id));
  const containers = new Set(inventory.containers.map(c => c.id));
  for (const room of inventory.rooms) {
    requireValid(!room.parentRoomId || rooms.has(room.parentRoomId), "A parent room is missing.");
  }
  verifyHierarchy(inventory.rooms, new Map(inventory.rooms.map(r => [r.id, r.parentRoomId])));

  // The desktop format also stores a contained box's ID in the itemId field.
  function readLinks(key, target, destinations) {
    const links = field(data, key);
    requireValid(Array.isArray(links), "Invalid location assignments.");
    const assigned = new Set();
    return links.map(link => {
      requireValid(link && typeof link === "object", "Invalid location assignment.");
      const itemId = guid(field(link, "itemId"));
      const destination = guid(field(link, target));
      requireValid(ids.has(itemId) && !rooms.has(itemId) && destinations.has(destination),
        "An assignment refers to a missing item or location.");
      requireValid(!assigned.has(itemId), "An entry can have only one room and one container.");
      assigned.add(itemId);
      return { itemId, [target]: destination };
    });
  }
  inventory.itemRooms = readLinks("itemRooms", "roomId", rooms);
  inventory.itemContainers = readLinks("itemContainers", "containerId", containers);
  verifyHierarchy(inventory.containers, new Map(inventory.itemContainers.map(l => [l.itemId, l.containerId])));
  return inventory;
}

export function backupJson(inventory) {
  const convertKeys = (_, value) => {
    if (!value || Array.isArray(value) || typeof value !== "object") return value;
    return Object.fromEntries(Object.entries(value).map(([key, entry]) =>
      [key[0].toUpperCase() + key.slice(1), entry]));
  };
  const pretty = JSON.stringify(inventory, convertKeys, 2);
  // Keep exports near the size limit importable, even with thousands of entries.
  return new Blob([pretty]).size <= maxBytes ? pretty : JSON.stringify(inventory, convertKeys);
}

export function saveRecord(inventory, kind, record, roomId, containerId) {
  const copy = structuredClone(inventory);
  if (kind === "rooms") record = { ...record, parentRoomId: roomId || null };
  const index = copy[kind].findIndex(row => row.id === record.id);
  if (index < 0) copy[kind].push(record);
  else copy[kind][index] = record;
  if (kind !== "rooms") {
    copy.itemRooms = copy.itemRooms.filter(link => link.itemId !== record.id);
    copy.itemContainers = copy.itemContainers.filter(link => link.itemId !== record.id);
    if (roomId) copy.itemRooms.push({ itemId: record.id, roomId });
    if (containerId) copy.itemContainers.push({ itemId: record.id, containerId });
  }
  return readInventory(copy);
}

export function removeRecord(inventory, kind, id) {
  const copy = structuredClone(inventory);
  copy[kind] = copy[kind].filter(row => row.id !== id);
  copy.itemRooms = copy.itemRooms.filter(link => link.itemId !== id && link.roomId !== id);
  copy.itemContainers = copy.itemContainers.filter(link => link.itemId !== id && link.containerId !== id);
  for (const room of copy.rooms) {
    if (room.parentRoomId === id) room.parentRoomId = null;
  }
  return copy;
}

export function indexInventory(inventory) {
  const records = new Map();
  for (const kind of Object.keys(labels)) {
    for (const row of inventory[kind]) records.set(row.id, row);
  }
  const parents = new Map(inventory.rooms.map(room => [room.id, room.parentRoomId]));
  const boxes = new Map(inventory.itemContainers.map(l => [l.itemId, l.containerId]));
  for (const link of inventory.itemRooms) parents.set(link.itemId, link.roomId);
  // Windows follows the outer container when a box moves to another room.
  // An explicit room is the fallback when none of the boxes has a room.
  function roomFor(id) {
    let room = parents.get(id);
    while (boxes.has(id)) {
      id = boxes.get(id);
      room = parents.get(id) ?? room;
    }
    return room;
  }
  const children = new Map();
  for (const [id, parentId] of [...parents, ...boxes]) {
    if (!parentId) continue;
    if (boxes.has(id) && parentId === parents.get(id) && roomFor(boxes.get(id))) continue;
    if (!children.has(parentId)) children.set(parentId, []);
    children.get(parentId).push(id);
  }

  function descendants(id) {
    const found = new Set();
    if (id) found.add(id);
    for (const current of found) {
      for (const child of children.get(current) ?? []) found.add(child);
    }
    return found;
  }

  function location(id) {
    const segments = [];
    let cursor = id;
    let room = roomFor(id);
    while (boxes.has(cursor) && segments.length < 12) {
      cursor = boxes.get(cursor);
      segments.unshift(records.get(cursor).name);
    }
    while (room && segments.length < 12) {
      segments.unshift(records.get(room).name);
      room = parents.get(room);
    }
    if (room || boxes.has(cursor)) segments.unshift("…");
    return segments.join(" › ");
  }
  return { parents, boxes, children, descendants, location, roomFor, records };
}
