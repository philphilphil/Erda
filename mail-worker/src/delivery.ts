/**
 * The Worker -> Erda hand-off: building the POST /email/inbound request and
 * deciding, from Erda's answer, whether a message is delivered, permanently
 * refused, or worth another try. Pure functions so the policy is testable
 * without a Durable Object.
 */

/** Keep retrying a message for this long after it was received, then drop it. */
export const MAX_AGE_MS = 7 * 24 * 60 * 60 * 1000;

/** First retry delay; doubles per failed attempt. */
export const BASE_RETRY_DELAY_MS = 30 * 1000;

/** Retry delay ceiling, so a homeserver that comes back is noticed within the hour. */
export const MAX_RETRY_DELAY_MS = 60 * 60 * 1000;

/**
 * Bound on one delivery attempt, response included. Generous because a 25 MiB
 * message travels through Cloudflare Access and the tunnel to the homeserver,
 * and far below the alarm handler's 15 minute wall-clock limit.
 */
export const FETCH_TIMEOUT_MS = 2 * 60 * 1000;

/** Erda's 202 body is a tiny JSON object; anything larger is not that body. */
const MAX_ACCEPT_BODY_BYTES = 4 * 1024;

export type Outcome =
	| { kind: "delivered"; status: "accepted" | "duplicate" }
	| { kind: "permanent"; httpStatus: number }
	| { kind: "retry"; reason: string; httpStatus?: number };

export interface DeliveryConfig {
	url: string;
	inboundSecret: string;
	accessClientId: string;
	accessClientSecret: string;
}

/** Delay before the next attempt after `failedAttempts` failures (>= 1). */
export function retryDelayMs(failedAttempts: number): number {
	const exponent = Math.max(0, failedAttempts - 1);
	// Cap the exponent too, so 2 ** n never overflows into Infinity.
	return Math.min(MAX_RETRY_DELAY_MS, BASE_RETRY_DELAY_MS * 2 ** Math.min(exponent, 30));
}

/**
 * Envelope values are normally printable ASCII and go out verbatim, as the
 * contract specifies. An SMTPUTF8 envelope can carry non-ASCII, which an HTTP
 * header cannot hold (fetch rejects code points above U+00FF, and Kestrel
 * rejects non-ASCII header bytes with a 400, which would drop the mail for
 * good). Such a value is percent-encoded as UTF-8 and the request is flagged
 * with `X-Envelope-Encoding: percent`; then BOTH values are encoded.
 */
const PRINTABLE_ASCII = /^[\x20-\x7e]*$/;

export function buildRequest(
	config: DeliveryConfig,
	raw: Uint8Array<ArrayBuffer>,
	envelopeFrom: string,
	envelopeTo: string,
	signal: AbortSignal,
): Request {
	const headers = new Headers({
		"Content-Type": "message/rfc822",
		Authorization: `Bearer ${config.inboundSecret}`,
		"CF-Access-Client-Id": config.accessClientId,
		"CF-Access-Client-Secret": config.accessClientSecret,
	});
	const verbatim = PRINTABLE_ASCII.test(envelopeFrom) && PRINTABLE_ASCII.test(envelopeTo);
	if (verbatim) {
		headers.set("X-Envelope-From", envelopeFrom);
		headers.set("X-Envelope-To", envelopeTo);
	} else {
		// Both values are encoded whenever the flag is set, so Erda never decides
		// per value. toWellFormed() replaces a lone surrogate, on which
		// encodeURIComponent would throw.
		headers.set("X-Envelope-From", encodeURIComponent(envelopeFrom.toWellFormed()));
		headers.set("X-Envelope-To", encodeURIComponent(envelopeTo.toWellFormed()));
		headers.set("X-Envelope-Encoding", "percent");
	}
	return new Request(config.url, {
		method: "POST",
		headers,
		// The stored bytes, untouched: Erda deduplicates on their SHA-256, so a
		// redelivery is only harmless if it is byte-identical.
		body: raw,
		// A missing or rejected Access token is answered with a login redirect;
		// following it would turn "not delivered" into a 200 HTML page.
		redirect: "manual",
		signal,
	});
}

/**
 * Success is exactly 202 with `{"status":"accepted"}` or `{"status":"duplicate"}`.
 * A 400 or 413 with an `application/json` body is Erda itself saying the
 * message is unacceptable, so retrying cannot help. The same codes from the
 * tunnel, a proxy or Kestrel's own limits carry no such verdict about the mail
 * and are retried. Everything else (401, 3xx login redirects, 5xx, a 200 HTML
 * page from a proxy, a malformed 202) is treated as transient.
 */
export async function classifyResponse(response: Response): Promise<Outcome> {
	const httpStatus = response.status;
	if (httpStatus !== 202) {
		await discardBody(response);
		if ((httpStatus === 400 || httpStatus === 413) && isJson(response)) return { kind: "permanent", httpStatus };
		return { kind: "retry", reason: "status", httpStatus };
	}

	const text = await readSmallText(response, MAX_ACCEPT_BODY_BYTES);
	if (text === null) return { kind: "retry", reason: "body-too-large", httpStatus };
	let parsed: unknown;
	try {
		parsed = JSON.parse(text);
	} catch {
		return { kind: "retry", reason: "body-not-json", httpStatus };
	}
	if (typeof parsed === "object" && parsed !== null && !Array.isArray(parsed)) {
		const status = (parsed as { status?: unknown }).status;
		if (status === "accepted" || status === "duplicate") return { kind: "delivered", status };
	}
	return { kind: "retry", reason: "body-unexpected", httpStatus };
}

/** One attempt; never throws. */
export async function deliver(
	config: DeliveryConfig,
	raw: Uint8Array<ArrayBuffer>,
	envelopeFrom: string,
	envelopeTo: string,
	timeoutMs: number = FETCH_TIMEOUT_MS,
): Promise<Outcome> {
	try {
		const signal = AbortSignal.timeout(timeoutMs);
		const response = await fetch(buildRequest(config, raw, envelopeFrom, envelopeTo, signal));
		return await classifyResponse(response);
	} catch (err) {
		const name = err instanceof Error ? err.name : "unknown";
		return { kind: "retry", reason: name === "TimeoutError" ? "timeout" : `network:${name}` };
	}
}

/** True when the media type, ignoring parameters such as charset, is application/json. */
function isJson(response: Response): boolean {
	const contentType = response.headers.get("Content-Type") ?? "";
	return contentType.split(";")[0]!.trim().toLowerCase() === "application/json";
}

async function discardBody(response: Response): Promise<void> {
	try {
		await response.body?.cancel();
	} catch {
		// Nothing to free.
	}
}

/** Reads at most `limit` bytes as UTF-8, or returns null if the body is longer. */
async function readSmallText(response: Response, limit: number): Promise<string | null> {
	if (!response.body) return "";
	const reader = response.body.getReader();
	const parts: Uint8Array[] = [];
	let total = 0;
	for (;;) {
		const { done, value } = await reader.read();
		if (done) break;
		total += value.byteLength;
		if (total > limit) {
			await reader.cancel();
			return null;
		}
		parts.push(value);
	}
	const bytes = new Uint8Array(total);
	let offset = 0;
	for (const part of parts) {
		bytes.set(part, offset);
		offset += part.byteLength;
	}
	return new TextDecoder().decode(bytes);
}
