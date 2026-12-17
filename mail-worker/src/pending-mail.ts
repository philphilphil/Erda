import { DurableObject } from "cloudflare:workers";
import { deliver, MAX_AGE_MS, retryDelayMs, type Outcome } from "./delivery";

/**
 * Raw messages are stored in slices because a single SQLite string, BLOB or
 * row in a Durable Object is capped at 8 MB, while a mail can be 25 MiB.
 */
export const CHUNK_BYTES = 1024 * 1024;

interface MetaRow extends Record<string, SqlStorageValue> {
	envelope_from: string;
	envelope_to: string;
	size: number;
	received_at: number;
	attempts: number;
}

/**
 * One object per inbound message: a durable outbox entry. `store` persists the
 * raw bytes and envelope before the email handler returns, so a homeserver
 * outage never loses mail; the alarm then pushes the message to Erda until it
 * is accepted, permanently refused, or too old, and deletes everything after.
 *
 * Alarms are at-least-once, so an attempt may repeat after Erda already took
 * the message. That is safe because Erda deduplicates on the SHA-256 of the
 * bytes and the bytes are sent exactly as received.
 */
export class PendingMail extends DurableObject<Env> {
	/**
	 * Stores the message and schedules its first delivery attempt. Resolves only
	 * once the write is durable (the output gate holds the RPC result until
	 * then); rejects if it is not, so the caller can refuse the SMTP transaction.
	 * The raw message arrives as a stream: RPC streams it with flow control, where
	 * a 25 MiB byte array would sit near the 32 MiB serialized-RPC limit.
	 */
	async store(raw: ReadableStream<Uint8Array>, envelopeFrom: string, envelopeTo: string): Promise<number> {
		const chunks = await readInChunks(raw, CHUNK_BYTES);
		const size = chunks.reduce((sum, c) => sum + c.byteLength, 0);
		const receivedAt = Date.now();
		const sql = this.ctx.storage.sql;

		this.ctx.storage.transactionSync(() => {
			sql.exec(`CREATE TABLE IF NOT EXISTS meta (
				id INTEGER PRIMARY KEY CHECK (id = 1),
				envelope_from TEXT NOT NULL,
				envelope_to TEXT NOT NULL,
				size INTEGER NOT NULL,
				received_at INTEGER NOT NULL,
				attempts INTEGER NOT NULL
			)`);
			sql.exec(`CREATE TABLE IF NOT EXISTS chunk (seq INTEGER PRIMARY KEY, data BLOB NOT NULL)`);
			// The single-row CHECK makes a second store into the same object fail
			// loudly instead of mixing two messages.
			sql.exec(
				`INSERT INTO meta (id, envelope_from, envelope_to, size, received_at, attempts) VALUES (1, ?, ?, ?, ?, 0)`,
				envelopeFrom,
				envelopeTo,
				size,
				receivedAt,
			);
			chunks.forEach((chunk, seq) => {
				sql.exec(`INSERT INTO chunk (seq, data) VALUES (?, ?)`, seq, chunk);
			});
		});
		// No await between the transaction and this call: both are coalesced into
		// one durable write.
		await this.ctx.storage.setAlarm(receivedAt);
		return size;
	}

	async alarm(): Promise<void> {
		const id = this.ctx.id.toString();
		const meta = this.loadMeta();
		if (!meta) {
			// A repeated alarm after the message was already delivered and purged.
			console.log({ event: "mail.alarm_without_message", id });
			return;
		}

		const attempt = meta.attempts + 1;
		// Counted before the attempt, so a crash mid-fetch still advances the backoff.
		this.ctx.storage.sql.exec(`UPDATE meta SET attempts = ? WHERE id = 1`, attempt);

		const outcome = await deliver(
			{
				url: this.env.ERDA_INBOUND_URL,
				inboundSecret: this.env.INBOUND_SECRET,
				accessClientId: this.env.ACCESS_CLIENT_ID,
				accessClientSecret: this.env.ACCESS_CLIENT_SECRET,
			},
			this.loadRaw(meta.size),
			meta.envelope_from,
			meta.envelope_to,
		);

		const now = Date.now();
		const ageMs = now - meta.received_at;
		const base = { id, size: meta.size, attempt, ageMs };

		if (outcome.kind === "delivered") {
			console.log({ event: "mail.delivered", ...base, status: outcome.status });
			await this.purge();
			return;
		}
		if (outcome.kind === "permanent") {
			console.error({ event: "mail.rejected_dropped", ...base, httpStatus: outcome.httpStatus });
			await this.purge();
			return;
		}

		const deadline = meta.received_at + MAX_AGE_MS;
		if (now >= deadline) {
			console.error({ event: "mail.expired_dropped", ...base, ...failure(outcome) });
			await this.purge();
			return;
		}
		// The last attempt lands on the deadline itself rather than being skipped.
		const next = Math.min(now + retryDelayMs(attempt), deadline);
		console.warn({ event: "mail.retry_scheduled", ...base, ...failure(outcome), nextInMs: next - now });
		await this.ctx.storage.setAlarm(next);
	}

	private loadMeta(): MetaRow | null {
		const sql = this.ctx.storage.sql;
		const table = sql.exec(`SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'meta'`).toArray();
		if (table.length === 0) return null;
		const rows = sql
			.exec<MetaRow>(`SELECT envelope_from, envelope_to, size, received_at, attempts FROM meta WHERE id = 1`)
			.toArray();
		return rows[0] ?? null;
	}

	private loadRaw(size: number): Uint8Array<ArrayBuffer> {
		const raw = new Uint8Array(size);
		let offset = 0;
		for (const row of this.ctx.storage.sql.exec<{ data: ArrayBuffer }>(`SELECT data FROM chunk ORDER BY seq`)) {
			const bytes = new Uint8Array(row.data);
			raw.set(bytes, offset);
			offset += bytes.byteLength;
		}
		if (offset !== size) throw new Error(`stored chunks hold ${offset} bytes, expected ${size}`);
		return raw;
	}

	private async purge(): Promise<void> {
		await this.ctx.storage.deleteAlarm();
		await this.ctx.storage.deleteAll();
	}
}

function failure(outcome: Extract<Outcome, { kind: "retry" }>): { reason: string; httpStatus?: number } {
	return outcome.httpStatus === undefined
		? { reason: outcome.reason }
		: { reason: outcome.reason, httpStatus: outcome.httpStatus };
}

/** Drains a byte stream into fixed-size slices (the last one may be shorter). */
async function readInChunks(stream: ReadableStream<Uint8Array>, chunkBytes: number): Promise<Uint8Array[]> {
	const chunks: Uint8Array[] = [];
	let current = new Uint8Array(chunkBytes);
	let filled = 0;
	const reader = stream.getReader();
	for (;;) {
		const { done, value } = await reader.read();
		if (done) break;
		let offset = 0;
		while (offset < value.byteLength) {
			const n = Math.min(chunkBytes - filled, value.byteLength - offset);
			current.set(value.subarray(offset, offset + n), filled);
			filled += n;
			offset += n;
			if (filled === chunkBytes) {
				chunks.push(current);
				current = new Uint8Array(chunkBytes);
				filled = 0;
			}
		}
	}
	if (filled > 0) chunks.push(current.slice(0, filled));
	return chunks;
}
