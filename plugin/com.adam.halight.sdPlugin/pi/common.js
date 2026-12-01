// Minimal property-inspector glue: loads this button's settings and saves changes.
var ws = null, ctx = null, settings = {};

function connectElgatoStreamDeckSocket(port, uuid, registerEvent, info, actionInfo) {
  ctx = uuid;
  try { settings = (JSON.parse(actionInfo).payload || {}).settings || {}; } catch (e) { settings = {}; }
  ws = new WebSocket("ws://127.0.0.1:" + port);
  ws.onopen = function () {
    ws.send(JSON.stringify({ event: registerEvent, uuid: uuid }));
    fill();
    save();   // store the defaults right away so a new button works before anything is changed
  };
  ws.onmessage = function (e) {
    var m = JSON.parse(e.data);
    if (m.event === "didReceiveSettings" && m.payload && m.payload.settings) {
      settings = m.payload.settings;
      fill();
    }
  };
  fill();
}

function save() {
  readForm();
  if (ws && ws.readyState === 1)
    ws.send(JSON.stringify({ event: "setSettings", context: ctx, payload: settings }));
}

document.addEventListener("DOMContentLoaded", function () {
  var els = document.querySelectorAll("input, select, textarea");
  for (var i = 0; i < els.length; i++) {
    els[i].addEventListener("change", save);
    els[i].addEventListener("input", save);
  }
});
