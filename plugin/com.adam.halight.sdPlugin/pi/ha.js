// Shared settings-page code: this button's settings, the shared Home Assistant connection,
// and entity/service lists fetched through the plugin.
var ws = null, ctx = null, actionUUID = null, settings = {}, global = {}, haLists = null;

function connectElgatoStreamDeckSocket(port, uuid, registerEvent, info, actionInfo) {
  ctx = uuid;
  try {
    var ai = JSON.parse(actionInfo);
    actionUUID = ai.action;
    settings = (ai.payload || {}).settings || {};
  } catch (e) { settings = {}; }
  ws = new WebSocket("ws://127.0.0.1:" + port);
  ws.onopen = function () {
    ws.send(JSON.stringify({ event: registerEvent, uuid: uuid }));
    ws.send(JSON.stringify({ event: "getGlobalSettings", context: uuid }));
    fillButton();
    saveButton();
  };
  ws.onmessage = function (e) {
    var m = JSON.parse(e.data);
    if (m.event === "didReceiveGlobalSettings") {
      global = (m.payload && m.payload.settings) || {};
      document.getElementById("url").value = global.url || "";
      document.getElementById("token").value = global.token || "";
      requestLists();
    } else if (m.event === "sendToPropertyInspector" && m.payload) {
      var st = document.getElementById("listStatus");
      if (m.payload.error) { st.textContent = m.payload.error; haLists = null; return; }
      haLists = m.payload;
      st.textContent = haLists.entities.length + " entities loaded from Home Assistant.";
      if (typeof onListsLoaded === "function") onListsLoaded();
    }
  };
  fillButton();
}

function requestLists() {
  if (!ws || ws.readyState !== 1) return;
  document.getElementById("listStatus").textContent = "Loading entities...";
  ws.send(JSON.stringify({ event: "sendToPlugin", action: actionUUID, context: ctx, payload: { cmd: "lists" } }));
}

function fillEntityList() {
  var dl = document.getElementById("entityList");
  if (!dl || !haLists) return;
  var only = dl.getAttribute("data-domain");   // e.g. "light" for the dimmer
  dl.innerHTML = "";
  haLists.entities.forEach(function (e) {
    if (only && e[0].indexOf(only + ".") !== 0) return;
    var o = document.createElement("option");
    o.value = e[0];
    o.label = e[1];
    o.textContent = e[1];
    dl.appendChild(o);
  });
}

function sendButton() {
  if (ws && ws.readyState === 1) ws.send(JSON.stringify({ event: "setSettings", context: ctx, payload: settings }));
}

var globalTimer = null;
function saveGlobal() {
  global.url = document.getElementById("url").value.trim();
  global.token = document.getElementById("token").value.trim();
  if (ws && ws.readyState === 1) ws.send(JSON.stringify({ event: "setGlobalSettings", context: ctx, payload: global }));
  clearTimeout(globalTimer);
  globalTimer = setTimeout(requestLists, 1000);
}

function wire(ids, fn) {
  ids.forEach(function (id) {
    var el = document.getElementById(id);
    el.addEventListener("change", fn);
    el.addEventListener("input", fn);
  });
}

document.addEventListener("DOMContentLoaded", function () {
  wire(["url", "token"], saveGlobal);
  document.getElementById("reload").addEventListener("click", function (e) { e.preventDefault(); requestLists(); });
});

// ---- Searchable dropdown (built by hand: the deck software's settings panel doesn't show <datalist> popups) ----
// combo("entity", function () { return [[value, label], ...]; }, onPick)
function combo(inputId, getOptions, onPick) {
  var input = document.getElementById(inputId);
  var wrap = document.createElement("div");
  wrap.style.position = "relative";
  wrap.style.flex = "1";
  wrap.style.display = "flex";
  input.parentNode.insertBefore(wrap, input);
  wrap.appendChild(input);

  var btn = document.createElement("span");
  btn.textContent = "▾";
  btn.style.cssText = "position:absolute;right:6px;top:50%;transform:translateY(-50%);cursor:pointer;color:#aaa;padding:0 4px;";
  wrap.appendChild(btn);

  var list = document.createElement("div");
  list.style.cssText = "display:none;position:absolute;left:0;right:0;top:100%;max-height:220px;overflow-y:auto;" +
    "background:#3a3a3a;border:1px solid #666;border-radius:3px;z-index:99;box-shadow:0 4px 12px rgba(0,0,0,.5);";
  wrap.appendChild(list);

  function show(filterText) {
    var q = (filterText || "").toLowerCase();
    var opts = getOptions() || [];
    list.innerHTML = "";
    var shown = 0;
    for (var i = 0; i < opts.length && shown < 80; i++) {
      var v = opts[i][0], label = opts[i][1] || "";
      if (q && v.toLowerCase().indexOf(q) < 0 && label.toLowerCase().indexOf(q) < 0) continue;
      var item = document.createElement("div");
      item.style.cssText = "padding:4px 8px;cursor:pointer;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;";
      item.innerHTML = "<span></span>" + (label && label !== v ? " <span style='color:#999'></span>" : "");
      item.firstChild.textContent = v;
      if (item.childNodes.length > 1) item.lastChild.textContent = label;
      item.setAttribute("data-v", v);
      item.onmouseenter = function () { this.style.background = "#505050"; };
      item.onmouseleave = function () { this.style.background = ""; };
      item.onmousedown = function (e) {
        e.preventDefault();
        input.value = this.getAttribute("data-v");
        list.style.display = "none";
        input.dispatchEvent(new Event("change"));
        if (onPick) onPick();
      };
      list.appendChild(item);
      shown++;
    }
    if (!shown) {
      var none = document.createElement("div");
      none.style.cssText = "padding:4px 8px;color:#999;";
      none.textContent = opts.length ? "No matches" : (document.getElementById("listStatus").textContent || "List not loaded yet");
      list.appendChild(none);
    }
    list.style.display = "block";
  }

  input.addEventListener("input", function () { show(input.value); });
  input.addEventListener("focus", function () { show(input.value); });
  input.addEventListener("blur", function () { setTimeout(function () { list.style.display = "none"; }, 150); });
  btn.addEventListener("mousedown", function (e) {
    e.preventDefault();
    if (list.style.display === "block") { list.style.display = "none"; return; }
    input.focus();
    show("");
  });
}

function entityOptions(domain) {
  if (!haLists) return [];
  return haLists.entities.filter(function (e) { return !domain || e[0].indexOf(domain + ".") === 0; });
}
