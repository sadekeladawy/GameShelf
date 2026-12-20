# Contributing to GameShelf

Start with the [build guide](docs/build.md) and [architecture](ARCHITECTURE.md). Use the issue templates to report a reproducible bug or describe a feature you would like to use.

## Before opening a pull request

1. Keep the change focused. Describe what a player will notice.
2. Run the relevant tests on Windows. For desktop changes, use a session with Explorer running and report any failed checks.
3. Use a disposable library and sample games. For a change to Save Vault, include a failure case that checks the original files byte for byte.
4. For visible changes, include a screenshot with sample data. Remove personal paths, notes, credentials and account identifiers.

Do not attach live save files, library exports, pairing codes, API keys or unfiltered logs to public issues. Local configuration belongs in ignored files. Never include a build with developer credentials.
