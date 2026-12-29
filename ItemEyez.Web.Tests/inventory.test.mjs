// Run with Node 22.7+ from the repository root using node --test ItemEyez.Web.Tests/inventory.test.mjs
import assert from "node:assert/strict";
import { test } from "node:test";
import { backupJson, indexInventory, readInventory, removeRecord, saveRecord } from "../ItemEyez.Web/wwwroot/inventory.js";

const room = "a0000000-0000-0000-0000-000000000001";
const closet = "a0000000-0000-0000-0000-000000000002";
const box = "b0000000-0000-0000-0000-000000000001";
const tin = "b0000000-0000-0000-0000-000000000002";
const key = "c0000000-0000-0000-0000-000000000001";

function fixture() {
  return readInventory({
    Rooms: [{ Id: room, Name: "Hall" }, { Id: closet, Name: "Closet", ParentRoomId: room }],
    Containers: [{ Id: box, Name: "Box" }, { Id: tin, Name: "Tin" }],
    Items: [{ Id: key.toUpperCase(), Name: "Key", Description: "Spare", Value: 12.34, Categories: "A, B" }],
    ItemContainers: [{ ItemId: key, ContainerId: tin }, { ItemId: tin, ContainerId: box }],
    ItemRooms: [{ ItemId: box, RoomId: closet }],
  });
}

test("desktop backup round-trips into the API snapshot with both kinds of links", () => {
  const snapshot = fixture();
  assert.deepEqual(readInventory(snapshot), snapshot);
  const backup = JSON.parse(backupJson(snapshot));
  assert.equal(backup.Items[0].Id, key);
  assert.equal(backup.Items[0].Value, 12.34);
  assert.equal(backup.ItemContainers[1].ContainerId, box);
  assert.equal(backup.Rooms[1].ParentRoomId, room);
  assert.deepEqual(readInventory(backup), snapshot);
});

test("room and container paths include indirect locations and descendants", () => {
  const index = indexInventory(fixture());
  assert.equal(index.location(key), "Hall › Closet › Box › Tin");
  assert.equal(index.location(room), "");
  assert.deepEqual(index.descendants(closet), new Set([closet, box, tin, key]));
  const moved = fixture();
  moved.itemRooms.push({ itemId: key, roomId: room });
  assert.equal(indexInventory(moved).location(key), "Hall › Closet › Box › Tin");
});

test("saving a draft leaves the displayed snapshot unchanged until a successful PUT", () => {
  const previous = fixture();
  const changed = saveRecord(previous, "items", { id: key, name: "Spare key" }, room, box);
  assert.deepEqual(previous, fixture());
  assert.equal(changed.items.length, 1);
  assert.equal(changed.items[0].name, "Spare key");
  assert.equal(indexInventory(changed).roomFor(key), closet);
  assert.equal(indexInventory(changed).location(key), "Hall › Closet › Box");
  const unassigned = saveRecord(changed, "items", changed.items[0], "", "");
  assert.equal(indexInventory(unassigned).location(key), "");
  const added = saveRecord(unassigned, "items", { id: crypto.randomUUID(), name: "New" }, "", tin);
  assert.equal(added.items.length, 2);
});

test("deleting locations keeps children and removes dangling references", () => {
  const snapshot = fixture();
  const withoutRoom = removeRecord(snapshot, "rooms", room);
  assert.equal(withoutRoom.rooms[0].parentRoomId, null);
  const withoutBox = removeRecord(withoutRoom, "containers", box);
  assert.equal(withoutBox.itemRooms.length, 0);
  assert.equal(withoutBox.itemContainers.length, 1);
  assert.equal(indexInventory(withoutBox).location(key), "Tin");
  const withoutItem = removeRecord(withoutBox, "items", key);
  assert.deepEqual(withoutItem.itemContainers, []);
  assert.deepEqual(readInventory(withoutItem), withoutItem);
});

test("rejects cycles, invalid fields, duplicate IDs and missing locations before import", () => {
  for (const corrupt of [
    data => delete data.items,
    data => delete data.itemRooms,
    data => delete data.itemContainers,
    data => { data.containers = null; },
    data => { data.rooms[0].parentRoomId = closet; },
    data => { data.rooms[1].parentRoomId = key; },
    data => data.itemContainers.push({ itemId: box, containerId: tin }),
    data => data.itemContainers.push({ itemId: key, containerId: box }),
    data => data.itemRooms.push({ itemId: closet, roomId: room }),
    data => data.itemRooms.push({ itemId: key, roomId: crypto.randomUUID() }),
    data => data.items.push({ id: room, name: "Duplicate" }),
    data => data.items.push({ id: "00000000-0000-0000-0000-000000000000", name: "Empty" }),
    data => { data.items[0].name = "   "; },
    data => { data.items[0].description = "x".repeat(65536); },
    data => { data.items[0].value = 0.001; },
    data => { data.items[0].value = 100000000; },
  ]) {
    const data = fixture();
    corrupt(data);
    assert.throws(() => readInventory(data), String(corrupt));
  }
});
