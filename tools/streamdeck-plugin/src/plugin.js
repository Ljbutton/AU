// Red Alert for Stream Deck: the plugin's entry point. It registers every action, reads the
// connection (host, port, key) from the plugin's global settings, runs the one /deck/state loop that
// all keys are drawn from, and passes presses, dial turns and Property Inspector messages on.

import streamDeck, { SingletonAction } from "@elgato/streamdeck";

import { ACTIONS } from "./actions.js";
import { StatePoller, connectionOf, probe, request } from "./client.js";
import { Deck, summary } from "./deck.js";

const log = streamDeck.logger.createScope("Red Alert");

const deck = new Deck({
	// Presses go where the state loop found Red Alert (the port set, or another of Red Alert's ports).
	// Only the action's path is logged, never the query (the key lives there).
	send: (path, query) => request(poller.target, "POST", path, query),
	log: (line) => log.info(line),
});

const poller = new StatePoller({
	onState: (state, at) => deck.setState(state, at),
	onStatus: (status, message) => {
		deck.setStatus(status);
		if (status !== "ok") log.info(`Red Alert: ${status}${message ? ` (${message})` : ""}`);
	},
	onPort: (port) => log.info(`Red Alert found on port ${port}.`),
});

/** Stops reading Red Alert's state a little after the last Red Alert key went out of view. */
let idleTimer = null;
function visibleChanged() {
	clearTimeout(idleTimer);
	if (deck.keys.size > 0) poller.start();
	else idleTimer = setTimeout(() => poller.stop(), 10_000);
}

const useConnection = (settings) => poller.setConnection(connectionOf(settings));

/** The Property Inspector's requests: test a connection, use a new one, or list the lobbies. */
async function fromInspector(payload) {
	const reply = (message) => streamDeck.ui.current?.sendToPropertyInspector(message).catch(() => {});
	if (payload?.event === "test") await reply({ event: "testResult", ...(await probe(connectionOf(payload))) });
	if (payload?.event === "connection") useConnection(payload);
	if (payload?.event === "hello") await reply({ event: "summary", ...summary(deck.state) });
}

/** One class for every action: what each one does lives in actions.js, keyed by its manifest UUID. */
class RedAlertAction extends SingletonAction {
	constructor(uuid) {
		super();
		this.manifestId = uuid;
	}

	onWillAppear(ev) {
		deck.appear(ev.action.id, ev.action, this.manifestId, ev.payload.settings);
		visibleChanged();
	}

	onWillDisappear(ev) {
		deck.disappear(ev.action.id);
		visibleChanged();
	}

	onDidReceiveSettings(ev) {
		deck.settings(ev.action.id, ev.payload.settings);
	}

	onKeyDown(ev) {
		return deck.keyDown(ev.action.id);
	}

	onDialDown(ev) {
		return deck.keyDown(ev.action.id);
	}

	onDialRotate(ev) {
		deck.dialRotate(ev.action.id, ev.payload.ticks);
	}

	onTouchTap(ev) {
		return deck.touchTap(ev.action.id);
	}

	onSendToPlugin(ev) {
		return fromInspector(ev.payload);
	}

	/** The inspector opened: give it the lobbies and players straight away (it asks again too). */
	onPropertyInspectorDidAppear() {
		return fromInspector({ event: "hello" });
	}
}

for (const action of ACTIONS) streamDeck.actions.registerAction(new RedAlertAction(action.uuid));

streamDeck.settings.onDidReceiveGlobalSettings((ev) => useConnection(ev.settings));

streamDeck
	.connect()
	.then(() => streamDeck.settings.getGlobalSettings())
	.then(useConnection)
	.catch((e) => log.error(`Couldn't start: ${e?.message ?? e}`));
