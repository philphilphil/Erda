import { cloudflareTest } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vitest/config";

export default defineConfig({
	plugins: [
		cloudflareTest({
			wrangler: { configPath: "./wrangler.jsonc" },
			miniflare: {
				// Test-only stand-ins for the secrets set with `wrangler secret put`.
				bindings: {
					ERDA_INBOUND_URL: "https://erda.example.com/email/inbound",
					INBOUND_SECRET: "test-inbound-secret",
					ACCESS_CLIENT_ID: "test-access-id",
					ACCESS_CLIENT_SECRET: "test-access-secret",
				},
			},
		}),
	],
});
