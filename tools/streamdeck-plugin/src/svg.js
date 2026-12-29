// Key art, drawn here as SVG and handed to Stream Deck with setImage, so every key shows Red Alert's
// live state: the lobby's number and phase with a red (Program) or green (Preview) tally border, a
// player's crewmate and name, the toggles' real on/off state. Stream Deck renders SVG with Qt, which
// only knows SVG Tiny, so this sticks to plain shapes, presentation attributes and text (no CSS, no
// filters, no arcs in paths, no dominant-baseline).

import { fit } from "./model.js";

const KEY = 144;
const DIAL_W = 200;
const DIAL_H = 100;

/** Red Alert's colours (caster.html's Red Alert theme). */
export const C = {
	bg: "#141417",
	bgDim: "#0b0b0d",
	fg: "#f4f4f6",
	muted: "#9a9aa4",
	line: "#2c2c33",
	red: "#e10600",
	redDark: "#4a0806",
	green: "#1fa143",
	amber: "#ffc15a",
	good: "#46c28b",
	danger: "#ff3b30",
	visor: "#9fd8ea",
	ink: "#0b0b0d",
};

/** The tally border and tag: on Program or in Preview. */
const TALLY = { pgm: C.red, pvw: C.green };
const HEALTH = { green: C.good, yellow: C.amber, red: C.danger };
const PHASES = {
	ingame: { label: "IN PLAY", fill: C.good },
	meeting: { label: "MEETING", fill: C.amber },
	lobby: { label: "LOBBY", fill: C.muted },
	ended: { label: "ENDED", fill: C.muted },
	menu: { label: "MENU", fill: C.muted },
};

/** A lobby's phase as a key words and colours it (an unknown one in its own words). */
const phaseOf = (phase) => PHASES[phase] ?? { label: String(phase ?? "").toUpperCase(), fill: C.muted };

/** Text made safe to put inside SVG (names come from players and organisers). */
export function esc(value) {
	return String(value ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
}

/** A text element; `o` takes size, weight, fill and anchor. */
function text(x, y, value, o = {}) {
	const anchor = o.anchor ? ` text-anchor="${o.anchor}"` : "";
	return `<text x="${x}" y="${y}" font-family="Arial, Helvetica, sans-serif" font-size="${o.size ?? 20}" font-weight="${o.weight ?? "bold"}" fill="${o.fill ?? C.fg}"${anchor}>${esc(value)}</text>`;
}

/** Text across the middle of a key. */
const centred = (y, value, o) => text(KEY / 2, y, value, { anchor: "middle", ...o });

/** A small quiet line. */
const NOTE = { weight: "normal", fill: C.muted };

const outline = (stroke, width) => (stroke ? ` stroke="${stroke}" stroke-width="${width}"` : "");
const rect = (x, y, w, h, rx, fill = C.fg, stroke, width) => `<rect x="${x}" y="${y}" width="${w}" height="${h}" rx="${rx}" fill="${fill}"${outline(stroke, width)}/>`;
const circle = (cx, cy, r, fill, stroke, width) => `<circle cx="${cx}" cy="${cy}" r="${r}" fill="${fill}"${outline(stroke, width)}/>`;
const shape = (d, fill = C.fg) => `<path d="${d}" fill="${fill}"/>`;
const line = (d, width, stroke = C.fg) => `<path d="${d}" fill="none"${outline(stroke, width)} stroke-linecap="round" stroke-linejoin="round"/>`;

/** A finished SVG as the data URL setImage and setFeedback take (base64, as Elgato's own examples). */
export function dataUrl(markup) {
	return "data:image/svg+xml;base64," + Buffer.from(markup, "utf8").toString("base64");
}

/** A colour made darker (factor below 1) or lighter (above 1). */
export function shade(hex, factor) {
	const m = /^#?([0-9a-f]{6})$/i.exec(hex ?? "");
	if (!m) return hex;
	const n = parseInt(m[1], 16);
	const part = (v) => Math.max(0, Math.min(255, Math.round(v * factor)));
	const out = (part(n >> 16) << 16) | (part((n >> 8) & 255) << 8) | part(n & 255);
	return "#" + out.toString(16).padStart(6, "0");
}

/**
 * A crewmate, facing right, in the player's colour: about 100 wide and 120 tall at scale 1, placed
 * with its top-left at (x, y). Dead players are dimmed.
 */
export function crewmate(x, y, scale, hex, dead = false) {
	const body = hex ?? C.line;
	return [
		`<g transform="translate(${x} ${y}) scale(${scale})"${dead ? ' opacity="0.3"' : ""}>`,
		rect(4, 40, 22, 52, 10, shade(body, 0.7), C.ink, 5),
		`<path d="M18 46 C18 22 34 8 50 8 C66 8 82 22 82 46 L82 108 Q82 116 74 116 L62 116 Q56 116 56 110 L56 98 L44 98 L44 110 Q44 116 38 116 L26 116 Q18 116 18 108 Z" fill="${body}" stroke="${C.ink}" stroke-width="5" stroke-linejoin="round"/>`,
		rect(46, 28, 46, 28, 14, C.visor, C.ink, 5),
		`<rect x="60" y="34" width="22" height="7" rx="3.5" fill="#ffffff" opacity="0.7"/></g>`,
	].join("");
}

/**
 * The strip across the top of every key when Red Alert can't be reached or the key is wrong, so a
 * dead connection never looks like a quiet stream.
 */
const STATUS = { offline: "OFFLINE", badkey: "WRONG KEY", nokey: "SET UP", old: "UPDATE RED ALERT", locked: "RED ALERT LOCKED" };

export function statusStrip(status, width) {
	const label = STATUS[status];
	if (!label) return "";
	return `<rect x="0" y="0" width="${width}" height="28" fill="${C.redDark}"/>` + text(width / 2, 20, label, { size: label.length > 10 ? 13 : 16, fill: "#ff8a80", anchor: "middle" });
}

/** A key or a dial strip: the background, its parts, the border (inset from the edge) and the status strip. */
function canvas(width, height, status, parts, bg, border) {
	let body = parts.join("") + border;
	// Without a live connection the last state is stale, so it's faded under the strip.
	if (STATUS[status]) body = `<g opacity="0.45">${body}</g>`;
	return `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}"><rect x="0" y="0" width="${width}" height="${height}" fill="${bg}"/>${body}${statusStrip(status, width)}</svg>`;
}

/** A key: a thin plain border, or one in a colour (null for none). */
function frame(v, parts, { bg = C.bg, border = C.line, width = border === C.line ? 2 : 8 } = {}) {
	return canvas(KEY, KEY, v.status, parts, bg, border ? rect(4, 4, KEY - 8, KEY - 8, 12, "none", border, width) : "");
}

// ---- Lobby keys ------------------------------------------------------------------------------

/** A lobby key: number, short name, phase, crew v impostors, tally border and a flashing sabotage. */
export function lobbyKey(v) {
	if (v.missing) return frame(v, [text(16, 60, v.no ?? "?", { size: 52, fill: C.muted }), text(14, 96, "NO LOBBY", { size: 18, fill: C.muted }), text(14, 122, "not live yet", { ...NOTE, size: 15 })]);
	const dim = v.online === false;
	const phase = dim ? { label: "OFFLINE", fill: C.muted } : phaseOf(v.phase);
	const fill = dim ? C.muted : C.fg;
	const parts = [text(16, 56, v.no ?? "?", { size: 52, fill })];
	const tally = TALLY[v.tally];
	if (tally) parts.push(rect(88, 12, 44, 24, 5, tally), text(110, 30, v.tally.toUpperCase(), { size: 16, anchor: "middle" }));
	if (!dim && HEALTH[v.health]) parts.push(circle(122, 52, 7, HEALTH[v.health]));
	parts.push(text(14, 82, phase.label, { size: 18, fill: phase.fill }), text(14, 106, fit(v.name, 12), { size: 18, weight: "normal", fill }));
	if (v.sabotage && !dim) {
		const left = Math.ceil(v.sabotage.left ?? 0);
		parts.push(rect(8, 112, 128, 26, 5, v.flash ? C.red : C.redDark), centred(131, `${fit(String(v.sabotage.system ?? "SABOTAGE").toUpperCase(), 8)} ${left}`, { size: 17 }));
	} else if (!dim && Number.isFinite(v.crew)) {
		parts.push(text(14, 132, `${v.crew}v${Number.isFinite(v.imps) ? v.imps : "?"}`, { size: 22 }));
		if (Number.isFinite(v.tasks)) parts.push(text(132, 132, `${Math.round(v.tasks)}%`, { ...NOTE, size: 17, anchor: "end" }));
	}
	return frame(v, parts, { bg: dim ? C.bgDim : C.bg, border: tally });
}

/** A Lobby key set to next or prev: the word, an arrow and where it goes (Best replay is a label key). */
function lobbyStepKey(v) {
	const parts = [shape(v.label === "PREV" ? "M92 30 L52 52 L92 74 Z" : "M52 30 L92 52 L52 74 Z"), centred(108, v.label, { size: 22 })];
	if (v.target) parts.push(centred(132, fit(`${v.target.no} ${v.target.name ?? ""}`, 13), { ...NOTE, size: 15 }));
	return frame(v, parts, v.mode === "preview" ? { border: C.green, width: 4 } : {});
}

// ---- Player camera keys ---------------------------------------------------------------------

// Both camera keys: the lobby's number top left, and NO CAM when its camera is off or not sending.
const lobbyTag = (v) => text(10, 22, v.lobbyNo ? `L${v.lobbyNo}` : "L?", { size: 16, fill: C.muted });
const noCamTag = (v) => (v.noCam ? centred(42, "NO CAM", { size: 14, fill: C.danger }) : "");

/**
 * A player camera key: the crewmate in the player's colour and their name, dimmed when dead, a ring
 * when the camera follows them (red while that camera is on stream) and ARMED while the pick waits for
 * play to resume.
 */
export function camKey(v) {
	const parts = [lobbyTag(v)];
	if (v.slotLabel) parts.push(text(134, 22, v.slotLabel, { size: 16, fill: C.muted, anchor: "end" }));
	if (!v.player) return frame(v, [...parts, crewmate(42, 30, 0.6, C.line), centred(132, "EMPTY", { size: 18, fill: C.muted })]);
	const { name, hex, dead } = v.player;
	const onAir = v.ring === "pgm";
	if (v.ring) parts.push(circle(72, 66, 48, "none", onAir ? C.red : C.fg, 6));
	parts.push(crewmate(42, 30, 0.6, hex, dead));
	if (dead) parts.push(centred(72, "DEAD", { fill: C.muted }));
	parts.push(centred(132, fit(name, 10), { fill: dead ? C.muted : C.fg }));
	if (v.armed) parts.push(rect(24, 80, 96, 26, 5, C.amber), centred(99, "ARMED", { size: 18, fill: C.ink }));
	parts.push(noCamTag(v));
	return frame(v, parts, onAir ? { border: C.red, width: 6 } : {});
}

/** A Player cam key set to next, prev or auto: the word, and who the camera follows now. */
export function camStepKey(v) {
	const parts = [lobbyTag(v), text(134, 22, v.label, { size: 18, anchor: "end" }), crewmate(48, 32, 0.5, v.current?.hex, v.current?.dead)];
	parts.push(v.current ? centred(132, fit(v.current.name, 10), { size: 18 }) : centred(132, v.label === "AUTO" ? "it picks" : "nobody", { ...NOTE, size: 16 }));
	if (v.label === "NEXT") parts.push(shape("M112 58 L132 72 L112 86 Z"));
	if (v.label === "PREV") parts.push(shape("M32 58 L12 72 L32 86 Z"));
	parts.push(noCamTag(v));
	// Arm: amber; into Preview (the default): green, as a Lobby key set to Preview; a cut: plain.
	const border = { arm: C.amber, preview: C.green }[v.mode];
	return frame(v, parts, border && { border, width: 4 });
}

// ---- Toggles and labelled keys --------------------------------------------------------------

/** A toggle: its name and a big ON/OFF (or the toggle's own words) in its state's colour. */
export function toggleKey(v) {
	let [fill, ink, word] = [C.line, C.muted, "?"];
	if (v.on === true) [fill, ink, word] = [v.onColour ?? C.green, v.onInk ?? C.fg, v.onText ?? "ON"];
	if (v.on === false) [fill, ink, word] = [v.offColour ?? C.bgDim, v.offInk ?? C.muted, v.offText ?? "OFF"];
	const label = v.label ?? "";
	// "AUTO GRID", "AUTO SWITCH"…: a small AUTO over the bigger name, so the long ones fit.
	const auto = /^AUTO (.+)$/.exec(label)?.[1];
	const parts = auto
		? [centred(24, "AUTO", { size: 14, fill: C.muted }), centred(46, auto, { size: auto.length > 9 ? 17 : 20 })]
		: [centred(40, label, { size: label.length > 9 ? 16 : 20 })];
	parts.push(rect(14, 58, 116, 62, 10, fill, fill === C.bgDim ? C.line : fill, 3));
	parts.push(centred(101, word, { size: word.length <= 3 ? 32 : word.length <= 5 ? 27 : 22, fill: ink }));
	return frame(v, parts, { border: null });
}

const ICONS = {
	take: [rect(22, 34, 38, 30, 4, "none", C.green, 6), line("M64 49 H84 M76 40 L86 49 L76 58", 6), rect(90, 34, 34, 30, 4, C.red)],
	wide: [line("M34 42 V28 H50 M94 28 H110 V42 M110 64 V78 H94 M50 78 H34 V64", 7), rect(54, 44, 36, 18, 3, C.muted)],
	cam: [rect(30, 34, 60, 40, 7), shape("M92 48 L116 36 V72 L92 60 Z"), circle(48, 54, 8, C.red)],
	full: [rect(32, 28, 80, 50, 4)],
	"2up": [rect(26, 34, 44, 34, 3), rect(74, 34, 44, 34, 3)],
	quad: [rect(34, 26, 36, 25, 3), rect(74, 26, 36, 25, 3), rect(34, 55, 36, 25, 3), rect(74, 55, 36, 25, 3)],
	grid: [24, 43, 62].flatMap((y) => [32, 60, 88].map((x) => rect(x, y, 24, 16, 2))),
	cams: [rect(28, 30, 40, 28, 5), shape("M70 40 L82 34 V54 L70 48 Z"), rect(62, 58, 40, 28, 5, C.muted), shape("M104 68 L116 62 V82 L104 76 Z", C.muted)],
	replay: [`<circle cx="72" cy="52" r="26" fill="none" stroke="${C.fg}" stroke-width="7" stroke-dasharray="130 34"/>`, shape("M40 30 L58 30 L52 46 Z"), shape("M64 40 L84 52 L64 64 Z", C.red)],
	play: [shape("M56 28 L96 52 L56 76 Z")],
	pause: [rect(50, 28, 15, 48, 3), rect(79, 28, 15, 48, 3)],
	back: [shape("M74 28 L36 52 L74 76 Z M112 28 L74 52 L112 76 Z")],
	forward: [shape("M32 28 L70 52 L32 76 Z M70 28 L108 52 L70 76 Z")],
	frameback: [rect(40, 28, 10, 48, 2), shape("M100 28 L56 52 L100 76 Z")],
	frameforward: [shape("M44 28 L88 52 L44 76 Z"), rect(94, 28, 10, 48, 2)],
	restart: [rect(34, 28, 10, 48, 2), shape("M80 28 L48 52 L80 76 Z M112 28 L80 52 L112 76 Z")],
	zoomin: [circle(64, 48, 22, "none", C.fg, 7), line("M80 64 L102 86 M54 48 H74 M64 38 V58", 7)],
	zoomout: [circle(64, 48, 22, "none", C.fg, 7), line("M80 64 L102 86 M54 48 H74", 7)],
	follow: [circle(72, 52, 22, "none", C.fg, 6), circle(72, 52, 6, C.red), line("M72 18 V32 M72 72 V86 M38 52 H52 M92 52 H106", 6)],
	angle: [rect(26, 30, 40, 28, 5), shape("M68 40 L80 34 V54 L68 48 Z"), line("M84 66 H112 M104 58 L112 66 L104 74 M60 82 H32 M40 74 L32 82 L40 90", 5, C.amber)],
	live: [circle(34, 52, 11, C.red), text(52, 63, "LIVE", { size: 30 })],
	panic: [shape("M72 18 L116 88 H28 Z"), rect(67, 40, 10, 28, 3, C.red), circle(72, 78, 5, C.red)],
	undo: [line("M50 40 H86 C102 40 112 50 112 63 C112 76 102 86 86 86 H52", 8), shape("M58 22 L34 40 L58 58 Z")],
	link: [rect(26, 40, 50, 24, 12, "none", C.fg, 7), rect(68, 40, 50, 24, 12, "none", C.fg, 7)],
};

/**
 * A key with an icon (or a big word when it has none), a title and a small line under it: Take, Wide,
 * Cut to cam, Layout, Replay, Break, Panic, Undo and Custom path.
 */
export function labelKey(v) {
	const parts = [];
	const alarm = v.fill === "red";
	const fill = v.dim ? C.muted : C.fg;
	if (ICONS[v.icon]) parts.push(`<g${v.dim ? ' opacity="0.4"' : ""}>${ICONS[v.icon].join("")}</g>`);
	else if (v.word) {
		const n = [...v.word].length;
		parts.push(centred(70, v.word, { size: n <= 2 ? 52 : n <= 3 ? 44 : n <= 5 ? 34 : n <= 7 ? 26 : 20, fill }));
	}
	if (v.title) {
		const n = [...v.title].length;
		parts.push(centred(v.sub ? 112 : 122, fit(v.title, 14), { size: n > 10 ? 16 : n > 8 ? 18 : 22, fill }));
	}
	if (v.sub) parts.push(centred(134, fit(v.sub, 15), { ...NOTE, size: 14, fill: alarm ? C.fg : C.muted }));
	const lit = v.lit && ({ green: C.green, amber: C.amber }[v.accent] ?? C.red);
	return frame(v, parts, { bg: alarm ? C.red : v.dim ? C.bgDim : C.bg, border: lit || (alarm ? null : C.line) });
}

// ---- Stream Deck + dials (the 200 x 100 touch strip under each dial) ---------------------------

/** A dial's strip: its parts, a line on what the dial does, and the border (dashed while a choice waits to be sent). */
function strip(v, parts, border = C.line) {
	return canvas(DIAL_W, DIAL_H, v.status, parts, C.bg, `<rect x="3" y="3" width="194" height="94" rx="8" fill="none" stroke="${border}" stroke-width="5"${v.pending ? ' stroke-dasharray="10 6"' : ""}/>`);
}

/** The Preview dial: the lobby in (or about to go into) Preview. */
function previewDial(v) {
	const parts = [text(12, 24, "PREVIEW", { size: 14, fill: C.green })];
	if (v.lobby) {
		const phase = v.lobby.online === false ? { label: "OFFLINE", fill: C.muted } : phaseOf(v.lobby.phase);
		parts.push(text(12, 74, v.lobby.no ?? "?", { size: 46 }), text(78, 52, fit(v.lobby.name, 11), { size: 18 }), text(78, 74, phase.label, { size: 14, fill: phase.fill }));
	} else parts.push(text(12, 66, "empty", { ...NOTE, size: 22 }));
	parts.push(text(188, 24, v.layout.toUpperCase(), { size: 13, fill: C.muted, anchor: "end" }), text(12, 92, "turn: pick · push: TAKE", { ...NOTE, size: 12 }));
	return strip(v, parts, v.lobby ? C.green : C.line);
}

/** The Player dial: who the target lobby's camera follows (or is about to). */
function playerDial(v) {
	const parts = [text(12, 24, v.lobbyNo ? `CAM L${v.lobbyNo}` : "CAM", { size: 14, fill: C.muted })];
	if (v.player) {
		const note = v.armed ? "ARMED" : v.onAir ? "ON STREAM" : v.following ? "following" : "picked";
		parts.push(crewmate(14, 32, 0.42, v.player.hex, v.player.dead), text(70, 56, fit(v.player.name, 10), { fill: v.player.dead ? C.muted : C.fg }));
		parts.push(text(70, 76, note, { size: 14, fill: v.armed ? C.amber : v.onAir ? C.red : C.muted }));
	} else parts.push(text(70, 60, v.lobbyNo ? "auto" : "no lobby", NOTE));
	if (v.noCam) parts.push(text(188, 24, "NO CAM", { size: 13, fill: C.danger, anchor: "end" }));
	parts.push(text(70, 92, "push: CUT · tap: WIDE", { ...NOTE, size: 12 }));
	return strip(v, parts, v.onAir ? C.red : v.armed ? C.amber : C.line);
}

/** The Replay dial: playing or paused, the speed and the newest clip. */
function replayDial(v) {
	const parts = [text(12, 24, "REPLAY", { size: 14, fill: v.onAir ? C.red : C.muted }), text(188, 24, `${v.speed ?? 100}%`, { size: 14, fill: C.muted, anchor: "end" })];
	if (v.onAir) {
		parts.push(v.playing ? shape("M14 38 L40 52 L14 66 Z") : `<rect x="14" y="38" width="9" height="28" fill="${C.fg}"/><rect x="29" y="38" width="9" height="28" fill="${C.fg}"/>`);
		parts.push(text(50, 60, v.playing ? "PLAYING" : "PAUSED"));
	} else parts.push(text(12, 60, v.ready ? `${v.ready} ready` : "no clips", { fill: v.ready ? C.fg : C.muted }));
	if (v.last) parts.push(text(12, 76, fit(v.last, 26), { ...NOTE, size: 13 }));
	// Clear of the strip's border (its descenders were cut off at 94).
	parts.push(text(12, 90, "turn: scrub · push: play/pause", { ...NOTE, size: 12 }));
	return strip(v, parts, v.onAir ? C.red : C.line);
}

const DRAW = { lobby: lobbyKey, lobbyStep: lobbyStepKey, cam: camKey, camStep: camStepKey, toggle: toggleKey, label: labelKey, previewDial, playerDial, replayDial };

/** Any view, drawn. */
export const render = (view) => DRAW[view.type](view);
