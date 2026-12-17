/**
 * Erda's inbound mail Worker. Email Routing hands every message for Erda's
 * address to `email()`, which stores it durably in its own PendingMail Durable
 * Object before returning; that object then delivers it to Erda's
 * POST /email/inbound with retries. There is deliberately no fetch handler.
 */
export { PendingMail } from "./pending-mail";

export default {
	async email(message, env): Promise<void> {
		const id = env.PENDING_MAIL.newUniqueId();
		try {
			const size = await env.PENDING_MAIL.get(id).store(message.raw, message.from, message.to);
			console.log({ event: "mail.stored", id: id.toString(), size, rawSize: message.rawSize });
		} catch (err) {
			console.error({
				event: "mail.store_failed",
				id: id.toString(),
				rawSize: message.rawSize,
				error: err instanceof Error ? err.name : "unknown",
			});
			// Rethrow: the message is not stored, so the sending server must not be
			// told it was accepted.
			throw err;
		}
	},
} satisfies ExportedHandler<Env>;
