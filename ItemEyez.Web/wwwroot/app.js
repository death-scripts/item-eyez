import { backupJson, indexInventory, labels, maxBytes, readInventory, removeRecord, saveRecord } from "./inventory.js";

const $ = selector => document.querySelector(selector);
const editor = $("#editor");
const confirmation = $("#confirmation");
const pageSize = 50;
const alphabetic = new Intl.Collator(undefined, { numeric: true, sensitivity: "base" });
const decimals = new Intl.NumberFormat(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
const mutationHeaders = { "X-ItemEyez": "1" };
let inventory;
let index;
let version;
let kind = "items";
let page = 0;
let editId;
let saving = false;
let toastTimer;

function text(tag, content, className) {
  const element = document.createElement(tag);
  element.textContent = content;
  if (className) element.className = className;
  return element;
}

function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  const use = document.createElementNS(svg.namespaceURI, "use");
  use.setAttribute("href", "#" + name);
  svg.setAttribute("aria-hidden", "true");
  svg.append(use);
  return svg;
}

function notify(message) {
  clearTimeout(toastTimer);
  $("#toast").textContent = message;
  $("#toast").hidden = false;
  toastTimer = setTimeout(() => $("#toast").hidden = true, 3200);
}

function message(target, description, reload = false) {
  target.hidden = false;
  target.replaceChildren(text("span", description));
  if (reload) {
    const link = text("a", "Reload page");
    link.href = "/";
    target.append(link);
  }
}

async function request(url, options = {}) {
  let response;
  try {
    response = await fetch(url, { cache: "no-store", signal: AbortSignal.timeout(30000), ...options });
  } catch {
    throw new Error("Couldn't reach ItemEyez. Check your connection and try again.");
  }
  if (response.ok) return response;
  if (response.status === 401) {
    throw Object.assign(new Error("Your session expired. Reload the page to sign in again."), { reload: true });
  }
  if (response.status === 412) {
    throw Object.assign(new Error("Another device changed this inventory. Your edits weren’t saved. Download a copy before reloading to keep them."), { reload: true });
  }
  if (response.status === 413) throw new Error("This inventory exceeds the 10 MB limit.");
  const body = await response.json().catch(() => null);
  throw new Error(body?.error || "ItemEyez couldn’t complete the request. Please try again.");
}

async function start() {
  const status = $("#sessionState");
  try {
    const session = await (await request("/api/session")).json();
    if (!session.user) {
      const providers = ["Google", "Facebook", "Development"].filter(name => session.providers.includes(name));
      for (const name of providers) $("#" + name).hidden = false;
      if (providers.length) status.hidden = true;
      else status.textContent = "Sign-in is unavailable. The site administrator needs to enable Google or Facebook.";
      if (new URLSearchParams(location.search).get("error") === "login") {
        message($("#alert"), "Sign-in didn’t finish. Choose a provider to try again.");
      }
      return;
    }
    $("#welcome").hidden = true;
    $("#account").hidden = false;
    const name = session.user.name || session.user.provider;
    $("#initial").textContent = Array.from(name.trim())[0]?.toLocaleUpperCase() || "?";
    $("#username").textContent = name;
    $("#accountMenu summary").setAttribute("aria-label", "Account menu for " + name);
    $("#provider").textContent = "Signed in with " + session.user.provider;
    await loadInventory();
  } catch (error) {
    status.hidden = true;
    message($("#alert"), error.message, true);
  }
}

async function loadInventory() {
  $("#refreshInventory").disabled = true;
  $("#workspace").inert = true;
  try {
    const data = await request("/api/inventory");
    const snapshot = readInventory(await data.json());
    showInventory(snapshot, data.headers.get("ETag"));
    $("#workspace").hidden = false;
    $("#alert").hidden = true;
  } catch (error) {
    message($("#alert"), error.message, true);
  } finally {
    $("#workspace").inert = false;
    $("#refreshInventory").disabled = false;
  }
}

function showInventory(snapshot, etag) {
  if (!etag) throw new Error("Couldn't verify the inventory version. Reload the page before editing.");
  inventory = snapshot;
  version = etag;
  index = indexInventory(inventory);
  for (const button of document.querySelectorAll("[data-kind]")) {
    button.querySelector("span").textContent = inventory[button.dataset.kind].length.toLocaleString();
  }
  updateSection();
}

function appendLocations(select, type, excluded = new Set()) {
  const group = document.createElement("optgroup");
  group.label = type === "rooms" ? "Rooms" : "Containers";
  const options = [];
  for (const entry of inventory[type]) {
    if (excluded.has(entry.id)) continue;
    const path = index.location(entry.id);
    options.push(new Option(path ? path + " › " + entry.name : entry.name, entry.id));
  }
  if (!options.length) return;
  options.sort((a, b) => alphabetic.compare(a.text, b.text));
  for (const option of options) group.append(option);
  select.append(group);
}

function updateSection() {
  const label = labels[kind];
  $("#add span").textContent = "Add " + label;
  $("#search").placeholder = "Search " + kind;
  const filter = $("#filter");
  const previous = filter.value;
  filter.replaceChildren(new Option("All locations", ""), new Option("Unassigned", "none"));
  appendLocations(filter, "rooms");
  if (kind !== "rooms") appendLocations(filter, "containers");
  if (previous === "none" || index.records.has(previous)) filter.value = previous;
  const columns = kind === "items" ? ["Name", "Location", "Categories", "Value"] :
    ["Name", kind === "rooms" ? "Parent room" : "Location", "Direct contents"];
  $("#columns").replaceChildren(...columns.map(title => text("span", title)));
  $("#results").classList.toggle("places", kind !== "items");
  renderRows();
}

function renderRows() {
  const query = $("#search").value.trim().toLocaleLowerCase();
  const place = $("#filter").value;
  const inside = index.descendants(place);
  const matches = inventory[kind].filter(row => {
    if (place === "none") {
      if (index.parents.get(row.id) || index.boxes.has(row.id)) return false;
    } else if (place && (!inside.has(row.id) || row.id === place)) return false;
    return !query || [row.name, row.description, row.categories, index.location(row.id)]
      .some(field => field?.toLocaleLowerCase().includes(query));
  }).sort((a, b) => alphabetic.compare(a.name, b.name));

  page = Math.min(page, Math.max(0, Math.ceil(matches.length / pageSize) - 1));
  const start = page * pageSize;
  const end = Math.min(start + pageSize, matches.length);
  $("#rows").replaceChildren(...matches.slice(start, end).map(renderRow));
  $("#range").textContent = matches.length
    ? (start + 1) + "–" + end + " of " + matches.length.toLocaleString() + " " + (matches.length === 1 ? labels[kind] : kind)
    : "0 " + kind;
  $("#previous").hidden = $("#next").hidden = matches.length <= pageSize;
  $("#previous").disabled = page === 0;
  $("#next").disabled = end >= matches.length;
  $("#columns").hidden = !matches.length;
  $("#empty").hidden = !!matches.length;
  if (!matches.length) {
    const filtered = query || place;
    $("#empty h2").textContent = filtered ? "No matches" : "No " + kind + " yet";
    $("#empty p").textContent = filtered ? "Try another search or location." : {
      items: "Add your first item or import a JSON backup from the desktop app.",
      containers: "Add a box, shelf or drawer to keep track of what’s inside.",
      rooms: "Start with a room. You can add closets and other spaces inside it later."
    }[kind];
    $("#resetSearch").hidden = !filtered;
  }
}

function renderRow(row) {
  const button = document.createElement("button");
  button.className = "row";
  const name = text("span", "", "record");
  const emblem = text("span", "", "emblem " + kind);
  emblem.append(icon(kind));
  const title = text("span", "");
  title.append(text("strong", row.name));
  if (row.description) title.append(text("small", row.description));
  name.append(emblem, title);
  const location = index.location(row.id);
  button.append(name, text("span", location || "Unassigned", "path"));
  if (kind === "items") {
    button.append(text("span", row.categories || "—", "tags"),
      text("span", row.value == null ? "—" : decimals.format(row.value), "value"));
  } else {
    const children = index.children.get(row.id) ?? [];
    const preview = children.slice(0, 3).map(id => index.records.get(id).name).join(", ");
    button.append(text("span", children.length ? children.length + " · " + preview : "Empty", "contents"));
  }
  button.append(icon("edit"));
  button.title = "Edit " + row.name;
  button.addEventListener("click", () => openEditor(row));
  return button;
}

function resetFilters() {
  $("#search").value = $("#filter").value = "";
  page = 0;
  renderRows();
}

function updateEditorRoom() {
  const room = $("#roomId");
  const box = $("#containerId").value;
  const inherited = box && index.roomFor(box);
  room.disabled = Boolean(inherited);
  if (inherited) room.value = inherited;
  $("#roomLabel").textContent = kind === "rooms" ? "Parent room" : inherited ? "Room (from container)" : "Room";
}

$("#containerId").addEventListener("change", updateEditorRoom);

function openEditor(entry = null) {
  editId = entry?.id;
  $("#editorTitle").textContent = (entry ? "Edit " : "Add ") + labels[kind];
  $("#name").value = entry?.name ?? "";
  $("#description").value = entry?.description ?? "";
  $("#categories").value = entry?.categories ?? "";
  $("#value").value = entry?.value ?? "";
  $("#boxField").hidden = kind === "rooms";
  $(".item-fields").hidden = kind !== "items";
  const excluded = index.descendants(editId);
  const room = $("#roomId");
  const box = $("#containerId");
  room.replaceChildren(new Option("None", ""));
  box.replaceChildren(new Option("None", ""));
  appendLocations(room, "rooms", excluded);
  if (kind !== "rooms") appendLocations(box, "containers", excluded);
  if (entry) {
    room.value = index.parents.get(editId) || "";
    box.value = index.boxes.get(editId) || "";
  } else {
    const filter = $("#filter").value;
    if (inventory.rooms.some(row => row.id === filter)) room.value = filter;
    if (inventory.containers.some(row => row.id === filter)) box.value = filter;
  }
  updateEditorRoom();
  $("#delete").hidden = !entry;
  $("#editor .notice").hidden = true;
  $("#editForm button[type=submit]").textContent = entry ? "Save changes" : "Add " + labels[kind];
  editor.showModal();
}

function backup(snapshot) {
  const link = document.createElement("a");
  link.href = URL.createObjectURL(new Blob([backupJson(snapshot)], { type: "application/json" }));
  link.download = "item-eyez-" + new Date().toISOString().slice(0, 10) + ".json";
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 60000);
}

async function save(snapshot, dialog, success) {
  if (saving) return;
  const notice = dialog.querySelector(".notice");
  const form = dialog.querySelector("form");
  saving = true;
  form.inert = true;
  dialog.setAttribute("aria-busy", "true");
  notice.hidden = true;
  try {
    const body = JSON.stringify(snapshot);
    if (new Blob([body]).size > maxBytes) throw new Error("This inventory exceeds the 10 MB limit.");
    const response = await request("/api/inventory", {
      method: "PUT", body,
      headers: { ...mutationHeaders, "Content-Type": "application/json", "If-Match": version }
    });
    showInventory(snapshot, response.headers.get("ETag"));
    confirmation.close();
    editor.close();
    notify(success);
  } catch (error) {
    message(notice, error.message, error.reload);
    if (error.reload) {
      const download = text("button", "Download unsaved copy", "button secondary");
      download.type = "button";
      download.addEventListener("click", () => backup(snapshot));
      notice.prepend(download);
    }
  } finally {
    saving = false;
    form.inert = false;
    dialog.removeAttribute("aria-busy");
  }
}

function confirmChange({ title, summary, action, snapshot, success, offerBackup }) {
  $("#confirmTitle").textContent = title;
  $("#summary").textContent = summary;
  $("#confirm").textContent = action;
  $("#confirmation .notice").hidden = true;
  $("#saveBackup").hidden = !offerBackup;
  $("#confirmForm").onsubmit = event => {
    event.preventDefault();
    save(snapshot, confirmation, success);
  };
  confirmation.showModal();
}

$("#editForm").addEventListener("submit", event => {
  event.preventDefault();
  try {
    const row = { id: editId ?? crypto.randomUUID(), name: $("#name").value.trim(), description: $("#description").value || null };
    if (kind === "items") {
      row.categories = $("#categories").value || null;
      row.value = $("#value").value === "" ? null : $("#value").valueAsNumber;
    }
    const snapshot = saveRecord(inventory, kind, row, $("#roomId").value, $("#containerId").value);
    save(snapshot, editor, editId ? "Changes saved" : "Added to inventory");
  } catch (error) {
    message($("#editor .notice"), error.message);
  }
});

$("#delete").addEventListener("click", () => {
  const row = index.records.get(editId);
  const warning = kind === "items" ? "This can’t be undone." : "The contents will stay in your inventory without this location.";
  confirmChange({
    title: "Delete " + labels[kind] + "?",
    summary: "Remove “" + row.name + "” from your inventory? " + warning,
    action: "Delete",
    snapshot: removeRecord(inventory, kind, editId),
    success: "Removed from inventory"
  });
});

$("#file").addEventListener("change", async event => {
  const file = event.target.files[0];
  event.target.value = "";
  if (!file) return;
  $("#alert").hidden = true;
  $("#workspace").inert = $("#account").inert = true;
  try {
    if (file.size > maxBytes) throw new Error("Choose a JSON backup under 10 MB.");
    const snapshot = readInventory(JSON.parse(await file.text()));
    const counts = Object.keys(labels).map(key => snapshot[key].length + " " +
      (snapshot[key].length === 1 ? labels[key] : key)).join(", ");
    confirmChange({
      title: "Replace inventory?",
      summary: "“" + file.name + "” contains " + counts + ". Importing replaces your entire inventory on every device. Export a backup first to keep your current data.",
      action: "Replace inventory",
      snapshot,
      success: "Backup imported",
      offerBackup: true
    });
  } catch (error) {
    message($("#alert"), error instanceof SyntaxError ? "Choose a valid ItemEyez JSON file." : error.message);
  } finally {
    $("#workspace").inert = $("#account").inert = false;
  }
});

for (const dialog of [editor, confirmation]) {
  dialog.addEventListener("cancel", event => { if (saving) event.preventDefault(); });
  for (const cancel of dialog.querySelectorAll(".cancel")) cancel.addEventListener("click", () => dialog.close());
}
for (const button of document.querySelectorAll("[data-kind]")) {
  button.addEventListener("click", () => {
    $(".sections [aria-current]").removeAttribute("aria-current");
    button.setAttribute("aria-current", "page");
    kind = button.dataset.kind;
    $("#search").value = $("#filter").value = "";
    page = 0;
    updateSection();
  });
}
$("#resetSearch").addEventListener("click", resetFilters);
for (const control of [$("#search"), $("#filter")]) {
  control.addEventListener("input", () => { page = 0; renderRows(); });
}
for (const button of [$("#previous"), $("#next")]) {
  button.addEventListener("click", () => {
    page += button.id === "next" ? 1 : -1;
    renderRows();
    $("#rows button")?.focus();
  });
}
$("#add").addEventListener("click", () => openEditor());
$("#import").addEventListener("click", () => $("#file").click());
$("#export").addEventListener("click", () => backup(inventory));
$("#saveBackup").addEventListener("click", () => backup(inventory));
// Another tab may have switched accounts. Refresh the identity alongside the data.
$("#refreshInventory").addEventListener("click", () => location.reload());
document.addEventListener("click", event => {
  if (!event.target.closest("#accountMenu")) $("#accountMenu").open = false;
});
document.addEventListener("keydown", event => {
  if (event.key === "Escape") $("#accountMenu").open = false;
});
$("#signOut").addEventListener("click", async () => {
  $("#accountMenu").open = false;
  document.body.inert = true;
  try {
    await request("/auth/logout", { method: "POST", headers: mutationHeaders });
    location.replace("/");
  } catch (error) {
    document.body.inert = false;
    message($("#alert"), error.message, true);
  }
});

// Avoid showing an older account's inventory when navigating back from sign-in.
window.addEventListener("pageshow", event => { if (event.persisted) location.reload(); });
start();
