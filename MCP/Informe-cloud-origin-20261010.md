# HTTP origin and host configuration

Use exact origin and host allowlists. An origin is the scheme, host, and optional port, without a path. Test that an expected origin is accepted and an unrelated origin is rejected. Trust TLS termination only at the intended proxy, and ensure the backend API remains on loopback.
