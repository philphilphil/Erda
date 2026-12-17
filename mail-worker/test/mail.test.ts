import { listDurableObjectIds, reset, runDurableObjectAlarm, runInDurableObject } from "cloudflare:test";
import { env } from "cloudflare:workers";
import { afterEach, beforeEach, describe, expect, it, vi, type MockInstance } from "vitest";
import worker from "../src/index";
import { BASE_RETRY_DELAY_MS, buildRequest, deliver, MAX_AGE_MS, MAX_RETRY_DELAY_MS, retryDelayMs } from "../src/delivery";
import { CHUNK_BYTES, type PendingMail } from "../src/pending-mail";

const ENVELOPE_FROM = "sender@example.com";
const ENVELOPE_TO = "erda@example.com";
const SUBJECT = "Quarterly figures";

interface Captured {
	url: string;
	method: string;
	redirect: string;
	headers: Record<string, string>;
	body: Uint8Array;
	hasSignal: boolean;
}

let captured: Captured[];
let fetchSpy: MockInstance<typeof fetch>;
let logs: unknown[][];

/** Queue of answers for successive delivery attempts. */
function answer(...responses: Array<() => Response | Promise<Response>>): void {
	const queue = [...responses];
	fetchSpy.mockImplementation(async (input, init) => {
		const request = new Request(input, init);
		captured.push({
			url: request.url,
			method: request.method,
			redirect: request.redirect,
			headers: Object.fromEntries(request.headers),
			body: new Uint8Array(await request.arrayBuffer()),
			hasSignal: request.signal !== undefined,
		});
		const next = queue.shift();
		if (!next) throw new Error("unexpected extra delivery attempt");
		return next();
	});
}

const accepted = () => Response.json({ status: "accepted" }, { status: 202 });
const duplicate = () => Response.json({ status: "duplicate" }, { status: 202 });
const status = (code: number, body = "nope", headers: HeadersInit = {}) => () =>
	new Response(body, { status: code, headers });

function sampleMessage(): Uint8Array<ArrayBuffer> {
	return new TextEncoder().encode(
		`From: Sender <${ENVELOPE_FROM}>\r\nTo: ${ENVELOPE_TO}\r\nSubject: ${SUBJECT}\r\n\r\nHello Erda.\r\n`,
	);
}

/** A stream that yields `bytes` in deliberately awkward slice sizes. */
function streamOf(bytes: Uint8Array, slice = 7_777): ReadableStream<Uint8Array> {
	let offset = 0;
	return new ReadableStream<Uint8Array>({
		pull(controller) {
			if (offset >= bytes.byteLength) {
				controller.close();
				return;
			}
			controller.enqueue(bytes.slice(offset, offset + slice));
			offset += slice;
		},
	});
}

function emailMessage(raw: ReadableStream<Uint8Array>, size: number, from = ENVELOPE_FROM, to = ENVELOPE_TO) {
	const message: ForwardableEmailMessage = {
		from,
		to,
		raw,
		rawSize: size,
		headers: new Headers({ subject: SUBJECT }),
		canBeForwarded: true,
		setReject: () => {
			throw new Error("the worker must never reject");
		},
		forward: () => Promise.reject(new Error("not used")),
		reply: () => Promise.reject(new Error("not used")),
	};
	return message;
}

/** Runs the real email() handler and returns the stub of the object it created. */
async function receive(bytes: Uint8Array, from?: string, to?: string): Promise<DurableObjectStub<PendingMail>> {
	const known = new Set((await listDurableObjectIds(env.PENDING_MAIL)).map((id) => id.toString()));
	await worker.email(emailMessage(streamOf(bytes), bytes.byteLength, from, to), env);
	const created = (await listDurableObjectIds(env.PENDING_MAIL)).filter((id) => !known.has(id.toString()));
	expect(created).toHaveLength(1);
	return env.PENDING_MAIL.get(created[0]!);
}

async function storedState(stub: DurableObjectStub<PendingMail>) {
	return runInDurableObject(stub, async (_instance: PendingMail, state) => {
		const tables = state.storage.sql
			.exec<{ name: string }>(`SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('meta', 'chunk')`)
			.toArray()
			.map((r) => r.name);
		const meta = tables.includes("meta")
			? state.storage.sql.exec<{ attempts: number; received_at: number }>(`SELECT attempts, received_at FROM meta`).one()
			: null;
		const chunks = tables.includes("chunk")
			? state.storage.sql.exec<{ n: number }>(`SELECT count(*) AS n FROM chunk`).one().n
			: 0;
		return { tables, meta, chunks, alarm: await state.storage.getAlarm() };
	});
}

async function setReceivedAt(stub: DurableObjectStub<PendingMail>, receivedAt: number) {
	await runInDurableObject(stub, (_instance: PendingMail, state) => {
		state.storage.sql.exec(`UPDATE meta SET received_at = ?`, receivedAt);
	});
}

async function expectPurged(stub: DurableObjectStub<PendingMail>) {
	const state = await storedState(stub);
	expect(state.tables).toEqual([]);
	expect(state.alarm).toBeNull();
	expect(await runDurableObjectAlarm(stub)).toBe(false);
}

async function sha256(bytes: Uint8Array): Promise<string> {
	const digest = await crypto.subtle.digest("SHA-256", bytes);
	return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

/**
 * The first attempt is scheduled for the moment of receipt, so the runtime
 * fires it by itself; tests queue Erda's answers first and wait for it here.
 * Later attempts are at least 30 s away and are run with runDurableObjectAlarm.
 */
async function waitFor(
	stub: DurableObjectStub<PendingMail>,
	done: (state: Awaited<ReturnType<typeof storedState>>) => boolean,
) {
	const deadline = Date.now() + 5_000;
	for (;;) {
		const state = await storedState(stub);
		if (done(state)) return state;
		if (Date.now() > deadline) throw new Error(`timed out waiting; last state ${JSON.stringify(state)}`);
		await scheduler.wait(10);
	}
}

const firstAttemptFailed = (s: Awaited<ReturnType<typeof storedState>>) => s.meta?.attempts === 1 && s.alarm !== null;
const purged = (s: Awaited<ReturnType<typeof storedState>>) => s.tables.length === 0 && s.alarm === null;


beforeEach(() => {
	captured = [];
	logs = [];
	fetchSpy = vi.spyOn(globalThis, "fetch");
	for (const level of ["log", "info", "warn", "error", "debug"] as const) {
		vi.spyOn(console, level).mockImplementation((...args: unknown[]) => {
			logs.push(args);
		});
	}
});

afterEach(async () => {
	// Nothing logged may carry addresses, the subject or a secret.
	const text = JSON.stringify(logs);
	for (const forbidden of [ENVELOPE_FROM, ENVELOPE_TO, "example.com", SUBJECT, "Hello Erda", "test-inbound-secret", "test-access-secret"]) {
		expect(text).not.toContain(forbidden);
	}
	vi.restoreAllMocks();
	await reset();
});

describe("email handler", () => {
	it("stores the message and envelope durably, then delivers it to Erda and clears storage", async () => {
		const bytes = sampleMessage();
		answer(status(503), accepted);
		const stub = await receive(bytes);

		// Erda was down: the message and envelope are held, with a retry pending.
		const held = await waitFor(stub, firstAttemptFailed);
		expect(held.tables.sort()).toEqual(["chunk", "meta"]);
		expect(held.chunks).toBe(1);

		expect(await runDurableObjectAlarm(stub)).toBe(true);
		expect(captured).toHaveLength(2);
		const sent = captured[1]!;
		expect(sent.url).toBe("https://erda.example.com/email/inbound");
		expect(sent.method).toBe("POST");
		expect(sent.redirect).toBe("manual");
		expect(sent.hasSignal).toBe(true);
		expect(sent.headers["content-type"]).toBe("message/rfc822");
		expect(sent.headers["authorization"]).toBe("Bearer test-inbound-secret");
		expect(sent.headers["cf-access-client-id"]).toBe("test-access-id");
		expect(sent.headers["cf-access-client-secret"]).toBe("test-access-secret");
		expect(sent.headers["x-envelope-from"]).toBe(ENVELOPE_FROM);
		expect(sent.headers["x-envelope-to"]).toBe(ENVELOPE_TO);
		expect(sent.headers["x-envelope-encoding"]).toBeUndefined();
		expect(sent.body).toEqual(bytes);

		await expectPurged(stub);
	});

	it("delivers straight away when Erda is up", async () => {
		answer(accepted);
		const stub = await receive(sampleMessage());
		await waitFor(stub, purged);
		expect(captured).toHaveLength(1);
		expect(JSON.stringify(logs)).toContain("mail.delivered");
	});

	it("treats a duplicate answer as delivered", async () => {
		answer(duplicate);
		const stub = await receive(sampleMessage());
		await waitFor(stub, purged);
		expect(captured).toHaveLength(1);
	});

	it("passes an empty bounce envelope sender through as an empty header", async () => {
		answer(accepted);
		const stub = await receive(sampleMessage(), "");
		await waitFor(stub, purged);
		expect(captured[0]!.headers["x-envelope-from"]).toBe("");
	});

	it("percent-encodes a non-ASCII envelope and flags it", async () => {
		answer(accepted);
		const stub = await receive(sampleMessage(), "jörg@example.com", "erda@example.com");
		await waitFor(stub, purged);
		const headers = captured[0]!.headers;
		expect(headers["x-envelope-encoding"]).toBe("percent");
		expect(decodeURIComponent(headers["x-envelope-from"]!)).toBe("jörg@example.com");
		expect(decodeURIComponent(headers["x-envelope-to"]!)).toBe("erda@example.com");
	});

	it("encodes a lone surrogate instead of throwing, and keeps an empty sender empty", async () => {
		answer(accepted);
		const stub = await receive(sampleMessage(), "", "erda\ud800@example.com");
		await waitFor(stub, purged);
		const headers = captured[0]!.headers;
		expect(headers["x-envelope-encoding"]).toBe("percent");
		expect(headers["x-envelope-from"]).toBe("");
		// RPC already replaces the surrogate on its way into the object; what matters
		// is that the mail is delivered with a decodable, well-formed value.
		const to = decodeURIComponent(headers["x-envelope-to"]!);
		expect(to.isWellFormed()).toBe(true);
		expect(to).toMatch(/^erda\ufffd+@example\.com$/);

		// And directly, without the RPC hop in between.
		const request = buildRequest(
			{ url: "https://erda.example.com/email/inbound", inboundSecret: "s", accessClientId: "i", accessClientSecret: "c" },
			sampleMessage(),
			"",
			"erda\ud800@example.com",
			new AbortController().signal,
		);
		expect(request.headers.get("x-envelope-from")).toBe("");
		expect(request.headers.get("x-envelope-to")).toBe("erda%EF%BF%BD%40example.com");
	});

	it("preserves every byte of a multi-megabyte non-ASCII message", async () => {
		const text = new TextEncoder().encode(
			"From: Grüße <sender@example.com>\r\nSubject: =?UTF-8?B?w6TDtsO8?=\r\n\r\nÄÖÜ ß 漢字 🙂 Ωμέγα\r\n",
		);
		// Just under Email Routing's 25 MiB inbound limit, to exercise the RPC
		// stream, the storage transaction and memory at realistic size.
		const noise = new Uint8Array(24 * 1024 * 1024 + 12_345);
		// Every byte value, including NUL, lone CR/LF and invalid UTF-8.
		for (let i = 0; i < noise.length; i++) noise[i] = (i * 131 + (i >>> 8)) & 0xff;
		const bytes = new Uint8Array(text.length + noise.length);
		bytes.set(text);
		bytes.set(noise, text.length);

		answer(status(500), accepted);
		const stub = await receive(bytes);
		const held = await waitFor(stub, firstAttemptFailed);
		expect(held.chunks).toBe(Math.ceil(bytes.length / CHUNK_BYTES));
		expect(held.chunks).toBeGreaterThan(1);

		await runDurableObjectAlarm(stub);
		expect(captured).toHaveLength(2);
		for (const attempt of captured) {
			expect(attempt.body.byteLength).toBe(bytes.byteLength);
			expect(await sha256(attempt.body)).toBe(await sha256(bytes));
		}
		await expectPurged(stub);
	});

	it("throws, so the sender is not told the mail was accepted, when storing fails", async () => {
		const broken = new ReadableStream<Uint8Array>({
			start(controller) {
				controller.enqueue(new Uint8Array([1, 2, 3]));
				controller.error(new Error("stream broke"));
			},
		});
		const known = new Set((await listDurableObjectIds(env.PENDING_MAIL)).map((id) => id.toString()));
		await expect(worker.email(emailMessage(broken, 3), env)).rejects.toThrow();
		const created = (await listDurableObjectIds(env.PENDING_MAIL)).filter((id) => !known.has(id.toString()));
		for (const id of created) {
			const state = await storedState(env.PENDING_MAIL.get(id));
			expect(state.tables).toEqual([]);
			expect(state.alarm).toBeNull();
		}
		expect(captured).toHaveLength(0);
		expect(JSON.stringify(logs)).toContain("mail.store_failed");
	});
});

describe("retries", () => {
	const transient: Array<[string, () => Response | Promise<Response>]> = [
		["a 500", status(500)],
		["a network error", () => Promise.reject(new TypeError("Network connection lost."))],
		["a timeout", () => Promise.reject(new DOMException("The operation timed out.", "TimeoutError"))],
		["a 302 login redirect", status(302, "", { Location: "https://example.cloudflareaccess.com/cdn-cgi/access/login" })],
		["a 200 HTML page", status(200, "<!doctype html><html><body>Sign in</body></html>", { "Content-Type": "text/html" })],
		["a 202 HTML page", status(202, "<html></html>", { "Content-Type": "text/html" })],
		["a 202 with an unknown status", () => Response.json({ status: "queued" }, { status: 202 })],
		["a 401", status(401)],
	];

	for (const [name, response] of transient) {
		it(`keeps the message and backs off after ${name}`, async () => {
			answer(response);
			const before = Date.now();
			const stub = await receive(sampleMessage());
			const state = await waitFor(stub, firstAttemptFailed);
			expect(state.chunks).toBe(1);
			expect(state.alarm).toBeGreaterThanOrEqual(before + BASE_RETRY_DELAY_MS);
			expect(state.alarm).toBeLessThanOrEqual(Date.now() + BASE_RETRY_DELAY_MS);
			expect(JSON.stringify(logs)).toContain("mail.retry_scheduled");
		});
	}

	it("doubles the delay per failure and delivers the identical bytes once Erda is back", async () => {
		const bytes = sampleMessage();
		answer(status(502), () => Promise.reject(new TypeError("down")), status(504), accepted);
		const stub = await receive(bytes);
		await waitFor(stub, firstAttemptFailed);

		await runDurableObjectAlarm(stub);
		let state = await storedState(stub);
		const second = state.alarm! - Date.now();
		await runDurableObjectAlarm(stub);
		state = await storedState(stub);
		const third = state.alarm! - Date.now();
		expect(state.meta?.attempts).toBe(3);
		expect(second).toBeGreaterThan(1.8 * BASE_RETRY_DELAY_MS);
		expect(third).toBeGreaterThan(1.8 * second);

		await runDurableObjectAlarm(stub);
		expect(captured).toHaveLength(4);
		for (const attempt of captured) expect(attempt.body).toEqual(bytes);
		await expectPurged(stub);
	});

	it("aborts an attempt that hangs past the fetch timeout", async () => {
		fetchSpy.mockImplementation(
			(input, init) =>
				new Promise<Response>((_resolve, reject) => {
					const signal = new Request(input, init).signal;
					signal.addEventListener("abort", () => reject(signal.reason));
				}),
		);
		const config = { url: "https://erda.example.com/email/inbound", inboundSecret: "s", accessClientId: "i", accessClientSecret: "c" };
		const outcome = await deliver(config, sampleMessage(), "a", "b", 50);
		expect(outcome).toEqual({ kind: "retry", reason: "timeout" });
	});

	it("caps the backoff at one hour", () => {
		expect(retryDelayMs(1)).toBe(BASE_RETRY_DELAY_MS);
		expect(retryDelayMs(2)).toBe(2 * BASE_RETRY_DELAY_MS);
		expect(retryDelayMs(7)).toBeLessThan(MAX_RETRY_DELAY_MS);
		expect(retryDelayMs(8)).toBe(MAX_RETRY_DELAY_MS);
		expect(retryDelayMs(1000)).toBe(MAX_RETRY_DELAY_MS);
	});

	it("schedules the last attempt on the seven-day deadline", async () => {
		answer(status(503), status(503));
		const stub = await receive(sampleMessage());
		await waitFor(stub, firstAttemptFailed);
		const receivedAt = Date.now() - MAX_AGE_MS + 5_000;
		await setReceivedAt(stub, receivedAt);
		await runDurableObjectAlarm(stub);
		expect((await storedState(stub)).alarm).toBe(receivedAt + MAX_AGE_MS);
	});

	it("drops the message with an error log once seven days have passed", async () => {
		answer(status(503), status(503));
		const stub = await receive(sampleMessage());
		await waitFor(stub, firstAttemptFailed);
		await setReceivedAt(stub, Date.now() - MAX_AGE_MS - 1);
		await runDurableObjectAlarm(stub);
		expect(captured).toHaveLength(2); // one last try before giving up
		await expectPurged(stub);
		expect(JSON.stringify(logs)).toContain("mail.expired_dropped");
	});

	it("tolerates an alarm that repeats after delivery", async () => {
		answer(accepted);
		const stub = await receive(sampleMessage());
		await waitFor(stub, purged);
		await runInDurableObject(stub, (instance: PendingMail) => instance.alarm());
		expect(captured).toHaveLength(1);
		await expectPurged(stub);
	});
});

describe("permanent refusals", () => {
	for (const code of [400, 413]) {
		it(`drops the message with an error log after Erda's JSON ${code}`, async () => {
			answer(() => Response.json({ error: "refused" }, { status: code, headers: { "Content-Type": "application/json; charset=utf-8" } }));
			const stub = await receive(sampleMessage());
			await waitFor(stub, purged);
			expect(captured).toHaveLength(1);
			await expectPurged(stub);
			expect(JSON.stringify(logs)).toContain("mail.rejected_dropped");
		});

		const foreign: Array<[string, () => Response]> = [
			["a plain-text", status(code, "Bad Request", { "Content-Type": "text/plain" })],
			["an HTML", status(code, "<html>Request Entity Too Large</html>", { "Content-Type": "text/html; charset=utf-8" })],
			["an empty, untyped", () => new Response(null, { status: code })],
		];
		for (const [kind, response] of foreign) {
			it(`retries ${kind} ${code} from something in front of Erda`, async () => {
				answer(response);
				const stub = await receive(sampleMessage());
				const state = await waitFor(stub, firstAttemptFailed);
				expect(state.chunks).toBe(1);
				expect(JSON.stringify(logs)).not.toContain("mail.rejected_dropped");
				expect(JSON.stringify(logs)).toContain("mail.retry_scheduled");
			});
		}
	}
});
