# ESPHome protocol harness

Checks the ESPHome native API core behind `WinUIAppKit.EspHome` (`WinUIAppKit/EspHome`). It links the protocol files unchanged; they have no WinUI or Windows-only code. The host, the pairing, mDNS advertising and the network checks need Windows and are not linked.

Covers:

- The protobuf wire format: every field kind the kit writes (floats included), read back; unknown fields skipped; truncated input refused.
- Node names: the PC's name in host-name form after the app's prefix, cut to 31 characters without a trailing hyphen; the product and manufacturer in the device info.
- Entity lists compared by what Home Assistant reads, so an equal list in a new instance needs no relist and a changed option or added entity does.
- The `Noise_NNpsk0_25519_ChaChaPoly_SHA256` handshake: the same key gives matching transport ciphers, a different key fails to authenticate.
- A real server on a local socket, driven by a client written here from the protocol description: the server hello, hello, device info, the entity list (select, switch, binary sensor, number, button, sensor), states on subscribe and on change (missing states included), select, switch, number and button commands reaching the device in order, ping, a client's disconnect, the server's relist, the exact wrong-key text Home Assistant needs, and the reply that tells an unencrypted client encryption is required.

Does not prove:

- That Home Assistant's own client agrees. The client here is written from the same reading of the protocol as the server, so a shared misreading would pass. `npm run test:interop` runs Home Assistant's client library against the server; see `tests/WinUIAppKit.EspHome.Interop/README.md`.
- Discovery (mDNS through Windows' DNS-SD API), the firewall rule, the protected store, or anything an app does with its entities. Those need an installed app and a Home Assistant instance.

Run with `npm test`, or alone with `scripts/dotnet run --project tests/WinUIAppKit.EspHome.Tests`. With `-- --serve <port> <base64 key>` it serves a test device until stopped instead, which the interop test uses.
