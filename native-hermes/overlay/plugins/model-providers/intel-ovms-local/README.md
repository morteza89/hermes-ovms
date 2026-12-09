# Intel OVMS local for native Hermes

Installer contract for Hermes `e06df9c` on Windows:

1. Ship this directory as `plugins/model-providers/intel-ovms-local/` relative to the Hermes source root.
2. Provision the runtime and its DLLs at `%LOCALAPPDATA%\HermesIntelOvms\runtime\ovms.exe` and its model configuration at `%LOCALAPPDATA%\HermesIntelOvms\models\llm.json`. The config must serve `qwen3.5-4b-int4-ov` and `Qwen3.8-27B-int4-ov` with those exact IDs.
3. Launch ordinary Hermes. There is no activation command, environment variable, API key, fixed port or Hermes profile update. Hermes discovers the bundled provider and recognizes its executable through the `external_process` auth registry. Select **Intel OVMS local** in `hermes model` or the `/model` picker. Existing defaults and hosted providers are untouched.

Listing models and constructing a chat client do not start OVMS. The first SDK connection starts one child per Hermes process on ephemeral IPv4 loopback REST and gRPC ports. Each HTTP connection is checked against the child's Windows TCP table before sending data. The provider reuses its own live child, replaces an exited child on the next connection, and terminates it on normal interpreter shutdown. It never takes over a previously running server. Forced parent termination does not run Python exit handlers.