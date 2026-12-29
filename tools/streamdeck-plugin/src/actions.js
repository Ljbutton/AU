// Every Red Alert action the plugin offers: what a press asks Red Alert to do (a /deck/... path and
// its query) and what the key shows (a view, drawn by svg.js). Pure functions of the key's settings and
// the latest /deck/state, so the tests cover the whole mapping without a Stream Deck.

import {
	COLOURS,
	camChoice,
	camOnProgram,
	findPlayer,
	lobbyByName,
	lobbyByNo,
	normLayout,
	playerById,
	playerHex,
	previewLobby,
	programLobby,
	sabotageLeft,
	stepLobby,
	stepPlayer,
	targetLobby,
	toggleOn,
} from "./model.js";

export const PLUGIN_UUID = "com.ljbutton.redalert";
const id = (name) => `${PLUGIN_UUID}.${name}`;

const LAYOUTS = { full: "FULL", "2up": "2-UP", quad: "QUAD", grid: "GRID", cams: "CAMS" };

/**
 * The toggles: the path each one's on/off/toggle goes to, and how its key words its state.
 * Red Alert's own state says which way each one is set, so the key never guesses.
 */
export const TOGGLES = {
	mute: { path: "voice/mute", label: "MUTE ALL", onText: "MUTED", onColour: "#e10600" },
	cue: { path: "voice/cue", label: "HEAR PREVIEW", onColour: "#46c28b", onInk: "#0b0b0d" },
	hold: { path: "hold", label: "HOLD", onText: "HELD", onColour: "#ffc15a", onInk: "#0b0b0d" },
	autogrid: { path: "auto/grid", label: "AUTO GRID" },
	autoswitch: { path: "auto/switch", label: "AUTO SWITCH" },
	standings: { path: "gfx/standings", label: "STANDINGS" },
	alerts: { path: "gfx/alerts", label: "ALERTS", offText: "PAUSED", offColour: "#ffc15a", offInk: "#0b0b0d" },
};

/**
 * Toggles Red Alert no longer has (people switch the stream): a key still set to one draws as removed
 * and says so when pressed, without sending anything (it never turns into another toggle).
 */
const REMOVED_TOGGLES = { autointermission: "AUTO INTER" };

/** The Replay key's operations and their titles. */
const REPLAY_OPS = {
	best: "BEST REPLAY",
	last: "PLAY LAST",
	that: "REPLAY THAT",
	live: "BACK TO LIVE",
	toggle: "PLAY/PAUSE",
	back: "BACK",
	forward: "FORWARD",
	frameback: "FRAME -",
	frameforward: "FRAME +",
	restart: "RESTART",
	zoomin: "ZOOM IN",
	zoomout: "ZOOM OUT",
	follow: "FOLLOW",
	angle: "ANGLE",
	slow: "SPEED",
};

const BREAKS = {
	brb: { word: "BRB", title: "BE RIGHT BACK" },
	soon: { word: "SOON", title: "STARTING SOON" },
	intermission: { word: "BREAK", title: "INTERMISSION" },
	sponsor: { word: "AD", title: "SPONSOR" },
	off: { word: "BACK", title: "END BREAK" },
};

/** A request for Red Alert, or why there isn't one (shown as an alert on the key). */
const go = (path, query = {}) => ({ path, query });
const refuse = (message) => ({ error: message });

/** A setting that must be one of a table's keys, else the fallback. */
const pick = (value, table, fallback) => (Object.hasOwn(table, value) ? value : fallback);
const posInt = (value) => {
	const n = Number.parseInt(String(value ?? "").trim(), 10);
	return Number.isFinite(n) && n > 0 ? n : null;
};
const withTransition = ({ t }, query = {}) => (t === "cut" || t === "swoosh" ? { ...query, t } : query);

/**
 * Keys saved before Preview became the default press: a key with settings of its own but no `mode` was
 * set up when the default was "cut", so it keeps cutting. (Every key set up since saves its mode.)
 */
const keepCut = (saved) => (saved && typeof saved === "object" && Object.keys(saved).length > 0 && !("mode" in saved) ? { mode: "cut" } : {});

/**
 * Best replay (the Lobby key's "Best replay", the Replay key's "Best replay"): Red Alert picks the best
 * recent clip (the same choice as the desk's N key) and puts it in Preview; Take plays it. The key shows
 * what it would pick (by its lobby and kind of play: no names) and is lit while a replay is in Preview.
 */
function bestView(state) {
	const best = state?.replay?.best;
	const staged = Boolean(state?.preview?.replay);
	return { icon: "replay", title: "BEST REPLAY", sub: staged ? "in Preview" : best?.title ?? "nothing yet", accent: "green", lit: staged, dim: !best && !staged };
}

/**
 * The newest team suggestion (the Lobby key set to "suggest"): Red Alert puts the newest one from the Watch
 * page that isn't in Preview yet into Preview (suggest/next); Take puts it on. The key shows how many are
 * waiting and the next one by its lobby and reason (never the team's own words), lit while there are any.
 */
function suggestView(state) {
	const count = state?.suggestions?.count ?? 0;
	const next = state?.suggestions?.next;
	const no = lobbyByName(state, next?.lobby)?.no;
	const where = Number.isFinite(no) ? `L${no}` : next?.lobby;
	return { word: String(count), title: "SUGGESTED", sub: next ? `${where} ${next.label}` : "none yet", accent: "green", lit: count > 0, dim: count === 0 };
}

/** A key's target lobby setting as the path segment Red Alert takes: "pgm", "pvw" or the number (null: none set). */
function targetSegment(settings) {
	if (settings.target === "pvw") return "pvw";
	if (settings.target === "lobby") return posInt(settings.lobbyNo);
	return "pgm";
}
const targetOf = (settings, state) => targetLobby(state, targetSegment(settings));

/** For the camera keys and the Player dial: a lobby's camera (whether it's off or not sending) and a player as a key draws them. */
function camView(state, lobby, player) {
	const cam = lobby?.cam ?? {};
	const following = Boolean(player && cam.following === player.id);
	return {
		lobbyNo: lobby?.no ?? null,
		noCam: cam.on === false || cam.sending === false,
		player: player ? { name: player.name, hex: playerHex(player), dead: Boolean(player.dead) } : null,
		// Set to follow that player when play resumes.
		armed: Boolean(player && cam.armed && cam.pick === player.id),
		following,
		onAir: following && camOnProgram(state, lobby),
	};
}

/**
 * Cutting to a lobby's camera keeps who it follows: "cam/cut" for the lobby on Program, and for any
 * other lobby the camera's own pick again (or "auto" when it picks by itself), without arming.
 */
export function camCutRequest(settings, state) {
	const seg = targetSegment(settings);
	if (seg === null) return refuse("Set the lobby number.");
	if (seg === "pgm") return go("cam/cut");
	const lobby = targetLobby(state, seg);
	const picked = playerById(lobby, lobby?.cam?.pick);
	return go(`cam/${seg}/${picked ? `slot${picked.slot}` : "auto"}`);
}

/**
 * The Custom path key's path, tidied: no leading /deck/, and never a key or the impostor flag. A path
 * copied from a link (lobby/Lobby%201) is decoded here, since the request encodes each part once.
 */
export function customRequest(settings) {
	const raw = String(settings.path ?? "").trim().replace(/^https?:\/\/[^/]+/i, "").replace(/^\/+/, "").replace(/^deck\//i, "");
	const [pathPart, queryPart = ""] = raw.split("?");
	const segments = pathPart.split("/").filter((s) => s.length > 0);
	if (segments.length === 0) return refuse("Type a path, for example gfx/skip.");
	const unusable = refuse("That path has characters Red Alert doesn't use.");
	let path;
	try {
		path = segments.map((s) => decodeURIComponent(s).trim()).join("/");
	} catch {
		return unusable;
	}
	if (/[\u0000-\u001f\u007f<>"\\?#]/.test(path) || path.split("/").some((s) => ["", ".", ".."].includes(s))) return unusable;
	if (/^state$/i.test(path) || /^img\//i.test(path)) return refuse("That path is for reading, not a press.");
	const query = {};
	for (const [k, v] of new URLSearchParams(queryPart)) if (k !== "key" && k !== "imp") query[k] = v;
	return go(path, query);
}

// ---- The actions ------------------------------------------------------------------------------

/** What a Lobby key is set to: a number, "next", "prev", "action" (Best replay) or "suggest". */
const lobbySetting = (s) => String(s.lobby ?? "1").trim().toLowerCase();
const isStep = (which) => which === "next" || which === "prev";
/** The lobby next or prev goes to: on from Preview's while the key stages (else, or with none there, from the one on stream). */
const nextLobby = (state, which, staging) => stepLobby(state, ((staging && previewLobby(state)) || programLobby(state))?.no, which === "next" ? 1 : -1);

const lobbyAction = {
	uuid: id("lobby"),
	// Select, then submit: a press puts the lobby in Preview, Take puts it on stream. "cut" goes straight on.
	defaults: { lobby: "1", mode: "preview", t: "" },
	legacy: keepCut,
	request(s, state) {
		const which = lobbySetting(s);
		// Best replay and the newest team suggestion: into Preview whatever the press is set to.
		if (which === "action") return go("replay/best");
		if (which === "suggest") return go("suggest/next");
		const n = posInt(which);
		// Adding builds a 2-up or quad in Preview one lobby at a time, so it takes a lobby number.
		if (s.mode === "add") return n ? go(`pvw/add/${n}`) : refuse("Set a lobby number to add it to Preview.");
		const preview = s.mode === "preview";
		let to = n;
		if (isStep(which)) to = preview ? nextLobby(state, which, true)?.no : which;
		if (!to) return refuse(isStep(which) ? "No live lobbies." : "Set the lobby number.");
		return preview ? go(`pvw/lobby/${to}`) : go(`lobby/${to}`, withTransition(s));
	},
	view(s, state, { receivedAt = 0, now = 0 }) {
		const which = lobbySetting(s);
		if (which === "action") return bestView(state);
		if (which === "suggest") return suggestView(state);
		if (isStep(which)) {
			const staging = s.mode === "preview" || s.mode === "add";
			const target = nextLobby(state, which, staging);
			return { type: "lobbyStep", label: which.toUpperCase(), mode: staging ? "preview" : "cut", target: target && { no: target.no, name: target.name } };
		}
		const no = posInt(which);
		const lobby = lobbyByNo(state, no);
		if (!lobby) return { type: "lobby", no: no ?? "?", missing: true };
		const left = sabotageLeft(lobby, receivedAt, now);
		return {
			...lobby,
			type: "lobby",
			online: lobby.online !== false,
			sabotage: left === null ? null : { system: lobby.sabotage.system, left },
			flash: Math.floor(now / 500) % 2 === 0,
		};
	},
};

const CAM_STEPS = ["next", "prev", "auto"];

/** Who a Player cam key is set to, as the path names them ("next", "slot2", "lime"); null when that isn't anyone. */
function camWho(s) {
	if (CAM_STEPS.includes(s.who)) return s.who;
	const colour = String(s.colour ?? "").toLowerCase();
	if (s.who === "colour") return COLOURS.includes(colour) ? colour : null;
	const slot = posInt(s.slot);
	return slot && slot <= 15 ? `slot${slot}` : null;
}

const camAction = {
	uuid: id("cam"),
	// Select, then submit: the camera (following that player) into Preview, Take puts it on. "cut" and "arm" as before.
	defaults: { target: "pgm", lobbyNo: "1", who: "slot", slot: "1", colour: "red", mode: "preview" },
	legacy: keepCut,
	request(s) {
		const seg = targetSegment(s);
		if (seg === null) return refuse("Set the lobby number.");
		const who = camWho(s);
		if (!who) return refuse("Set the player slot (1 to 15) or colour.");
		return go(`cam/${seg}/${who}`, { arm: { arm: "1" }, cut: {} }[s.mode] ?? { to: "pvw" });
	},
	view(s, state) {
		const lobby = targetOf(s, state);
		if (CAM_STEPS.includes(s.who)) {
			const { player, ...cam } = camView(state, lobby, camChoice(lobby));
			return { ...cam, type: "camStep", label: s.who.toUpperCase(), mode: s.mode === "arm" || s.mode === "cut" ? s.mode : "preview", current: player };
		}
		const cam = camView(state, lobby, findPlayer(lobby, camWho(s)));
		return { ...cam, type: "cam", slotLabel: s.who === "colour" ? "" : `#${posInt(s.slot) ?? "?"}`, ring: cam.following ? (cam.onAir ? "pgm" : "on") : null };
	},
};

/** The numbers of the lobbies in Preview, for the Take key's line. */
function stagedNumbers(state) {
	const slots = Array.isArray(state?.preview?.slots) ? state.preview.slots : [];
	return slots.map((name) => lobbyByName(state, name)?.no).filter((n) => Number.isFinite(n));
}

/** The layout a Take goes on as: the key's own, else Preview's. */
const takenAs = (s, state) => pick(s.as, LAYOUTS, normLayout(state?.preview?.layout));

const takeAction = {
	uuid: id("take"),
	defaults: { as: "", t: "" },
	request: (s) => go("take", withTransition(s, Object.hasOwn(LAYOUTS, s.as) ? { as: s.as } : {})),
	/** "TAKE" (the submit key), and what's in Preview: its lobbies and layout, or the replay it plays. */
	view(s, state) {
		const take = { icon: "take", title: "TAKE", accent: "green" };
		const replay = state?.preview?.replay;
		if (replay) {
			const no = lobbyByName(state, replay.lobby)?.no;
			return { ...take, sub: `REPLAY${Number.isFinite(no) ? ` L${no}` : ""}`, lit: true };
		}
		const staged = stagedNumbers(state).map((n) => `L${n}`);
		if (staged.length === 0) return { ...take, sub: "nothing staged", dim: true };
		return { ...take, sub: [...staged, LAYOUTS[takenAs(s, state)]].join(" "), lit: true };
	},
};

const wideAction = {
	uuid: id("wide"),
	defaults: {},
	request: () => go("wide"),
	view(s, state) {
		const on = programLobby(state);
		return { icon: "wide", title: "WIDE", sub: on ? `L${on.no} whole map` : "" };
	},
};

const camCutAction = {
	uuid: id("camcut"),
	defaults: { target: "pgm", lobbyNo: "1" },
	request: camCutRequest,
	view(s, state) {
		const lobby = targetOf(s, state);
		const { noCam, player } = camView(state, lobby, camChoice(lobby));
		const sub = lobby ? `L${lobby.no}${player ? ` ${player.name}` : ""}` : "no lobby";
		return { icon: "cam", title: noCam ? "NO CAM" : "CUT TO CAM", sub, accent: "red", lit: camOnProgram(state, lobby), dim: !lobby || noCam };
	},
};

const layoutAction = {
	uuid: id("layout"),
	defaults: { layout: "quad" },
	request: (s) => go(`layout/${pick(s.layout, LAYOUTS, "quad")}`),
	view(s, state) {
		const layout = pick(s.layout, LAYOUTS, "quad");
		const onProgram = normLayout(state?.program?.layout) === layout;
		const inPreview = !onProgram && normLayout(state?.preview?.layout) === layout && stagedNumbers(state).length > 0;
		return { icon: layout, title: LAYOUTS[layout], accent: onProgram ? "red" : "green", lit: onProgram || inPreview };
	},
};

const replayAction = {
	uuid: id("replay"),
	defaults: { op: "last" },
	request: (s) => go(`replay/${pick(s.op, REPLAY_OPS, "last")}`),
	view(s, state) {
		const op = pick(s.op, REPLAY_OPS, "last");
		const r = state?.replay ?? {};
		const v = { icon: op, title: REPLAY_OPS[op], accent: "green", dim: !r.onAir };
		switch (op) {
			case "best":
				return bestView(state);
			case "last":
				return { ...v, icon: "play", sub: r.last?.title ?? (r.ready ? `${r.ready} ready` : "no clips yet"), lit: r.ready > 0, dim: !r.ready && !r.last };
			case "that": {
				const on = programLobby(state);
				return { ...v, icon: "replay", sub: on ? `L${on.no} last seconds` : "", dim: false };
			}
			case "live":
				return { ...v, accent: "red", lit: Boolean(r.onAir) };
			case "toggle":
				return { ...v, icon: r.playing ? "pause" : "play", sub: r.onAir ? (r.playing ? "playing" : "paused") : "" };
			case "slow":
				return { ...v, icon: null, word: `${r.speed ?? 100}%`, sub: "100 / 50 / 25", dim: false };
			default:
				return v;
		}
	},
};

const toggleAction = {
	uuid: id("toggle"),
	defaults: { which: "mute", press: "toggle" },
	request(s) {
		if (Object.hasOwn(REMOVED_TOGGLES, s.which)) return refuse("Automatic switching was removed: people switch the stream.");
		return go(`${TOGGLES[pick(s.which, TOGGLES, "mute")].path}/${s.press === "on" || s.press === "off" ? s.press : "toggle"}`);
	},
	view(s, state) {
		if (Object.hasOwn(REMOVED_TOGGLES, s.which)) return { title: REMOVED_TOGGLES[s.which], sub: "removed", dim: true };
		const which = pick(s.which, TOGGLES, "mute");
		return { ...TOGGLES[which], type: "toggle", on: toggleOn(state, which) };
	},
};

const breakAction = {
	uuid: id("break"),
	defaults: { kind: "brb" },
	request: (s) => go(`break/${pick(s.kind, BREAKS, "brb")}`),
	view: (s) => BREAKS[pick(s.kind, BREAKS, "brb")],
};

/**
 * Panic: fade to Be right back, mute every lobby voice, hold. While that panic is on in full (Red Alert's
 * state says so), the key shows it and a press undoes it, as the desk's Panic button does. It asks for
 * the panic's own undo (panic/undo), never a plain Undo: a key whose state is a moment behind can't take
 * back the last switch by mistake.
 */
const panicAction = {
	uuid: id("panic"),
	defaults: {},
	request: (s, state) => go(state?.panic ? "panic/undo" : "panic"),
	view: (s, state) => ({
		icon: "panic",
		fill: "red",
		...(state?.panic ? { title: "UNDO PANIC", sub: "press: back on air", lit: true, accent: "amber" } : { title: "PANIC", sub: "BRB + mute" }),
	}),
};

/**
 * Undo / Back: takes back the panic while there is one, else an automatic switch away from a lobby that
 * dropped, else the last switch made by hand. Lit while a panic is on.
 */
const undoAction = {
	uuid: id("undo"),
	defaults: {},
	request: () => go("undo"),
	view: (s, state) => ({ icon: "undo", title: "UNDO", sub: state?.panic ? "the panic" : "back", accent: "amber", lit: Boolean(state?.panic) }),
};

const customAction = {
	uuid: id("custom"),
	defaults: { path: "gfx/skip", label: "" },
	request: customRequest,
	view(s) {
		const word = String(s.label ?? "").trim();
		const sub = String(s.path ?? "").trim();
		return word ? { word, sub } : { icon: "link", title: sub.split("/").filter(Boolean).slice(-2).join(" ").toUpperCase() || "CUSTOM", sub };
	},
};

// ---- Stream Deck + dials ------------------------------------------------------------------------

/**
 * The Preview dial. Turning picks the lobby to stage (shown at once, sent when the dial rests),
 * pushing takes Preview to Program, a tap on the strip clears Preview.
 */
const previewDial = {
	uuid: id("dial.preview"),
	dial: true,
	// Push takes Preview, so a lobby still waiting to be staged goes in first.
	flushFirst: true,
	defaults: { as: "", t: "" },
	/** The lobby number a turn of `ticks` lands on, from the one about to be staged or else Preview. */
	rotate: (s, state, pending, ticks) => stepLobby(state, pending ?? previewLobby(state)?.no ?? programLobby(state)?.no, ticks)?.no ?? null,
	commit: (s, state, pending) => go(`pvw/lobby/${pending}`),
	request: takeAction.request,
	touch: () => go("pvw/clear"),
	view(s, state, ctx, pending) {
		const layout = takenAs(s, state);
		return {
			type: "previewDial",
			pending: pending != null,
			layout: layout === "none" ? "" : LAYOUTS[layout] ?? layout,
			lobby: pending != null ? lobbyByNo(state, pending) : previewLobby(state),
		};
	},
};

/** The camera path for the player the Player dial landed on, or null when there's none (or they've gone). */
function dialledPath(s, state, pending) {
	const player = playerById(targetOf(s, state), pending);
	return player ? `cam/${targetSegment(s)}/slot${player.slot}` : null;
}

/**
 * The Player dial. Turning picks the next living player for the target lobby's camera (armed: it
 * follows them without a cut), pushing cuts to that camera, a tap on the strip goes back wide.
 */
const playerDial = {
	uuid: id("dial.player"),
	dial: true,
	defaults: { target: "pgm", lobbyNo: "1" },
	rotate(s, state, pending, ticks) {
		const lobby = targetOf(s, state);
		return stepPlayer(lobby, pending ?? camChoice(lobby)?.id, ticks)?.id ?? null;
	},
	commit(s, state, pending) {
		const path = dialledPath(s, state, pending);
		return path ? go(path, { arm: "1" }) : refuse("That player has gone.");
	},
	request(s, state, pending) {
		const path = dialledPath(s, state, pending);
		return path ? go(path) : camCutRequest(s, state);
	},
	touch: () => go("wide"),
	view(s, state, ctx, pending) {
		const lobby = targetOf(s, state);
		return { ...camView(state, lobby, pending != null ? playerById(lobby, pending) : camChoice(lobby)), type: "playerDial", pending: pending != null };
	},
};

/**
 * How the Replay dial turns into requests: Red Alert ignores the same request twice within 300 ms, so
 * turns are gathered up and sent at most every 320 ms; a slow turn steps frame by frame, a fast one
 * (3 notches or more waiting) jumps by seconds.
 */
export function scrubStep(pending) {
	if (!pending) return null;
	if (Math.abs(pending) >= 3) return { op: pending > 0 ? "forward" : "back", consumed: pending };
	return { op: pending > 0 ? "frameforward" : "frameback", consumed: Math.sign(pending) };
}

const replayDial = {
	uuid: id("dial.replay"),
	dial: true,
	scrub: true,
	defaults: {},
	request: () => go("replay/toggle"),
	touch: () => go("replay/slow"),
	view: (s, state) => ({ ...state?.replay, type: "replayDial", last: state?.replay?.last?.title }),
};

/** Every action, by its manifest UUID. A view says what its key shows: a labelled key unless it names another type, under `status` (the strip at the top). */
export const ACTIONS = [
	lobbyAction,
	camAction,
	takeAction,
	wideAction,
	camCutAction,
	layoutAction,
	replayAction,
	toggleAction,
	breakAction,
	panicAction,
	undoAction,
	customAction,
	previewDial,
	playerDial,
	replayDial,
].map((a) => ({ ...a, view: (s, state, ctx, pending) => ({ type: "label", ...a.view(s, state, ctx, pending), status: ctx.status }) }));

export const BY_UUID = Object.fromEntries(ACTIONS.map((a) => [a.uuid, a]));

/**
 * An action's settings with its defaults filled in (a new key has none of its own yet), and a key saved
 * before a default changed keeping what it had.
 */
export const settingsOf = (action, settings) => ({ ...action.defaults, ...action.legacy?.(settings), ...settings });
