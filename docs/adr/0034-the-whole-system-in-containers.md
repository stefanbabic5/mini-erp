# ADR-0034: The whole system starts in containers with one command

**Status:** Accepted · **Date:** 2026-12-31

## Context
Trying the system takes the .NET SDK and several terminals: the containers, the migrator, the API, the simulator and the demo data. With the UI, Node would join them. Somebody who only wants to see it should need Docker and nothing else (specification §8).

[ADR-0020](0020-e-invoice-simulator.md) kept our own programs out of `compose.yaml`, because development would need a new image after every change. That reason still holds for development.

## Decision
- **A second file, `compose.app.yaml`, adds our programs** to the finished products of `compose.yaml`: the migrator, the API, the e-invoice simulator, `MiniErp.Web` with the UI ([ADR-0033](0033-login-on-the-server.md)) and the demo data. One command starts everything:

  ```bash
  docker compose -f compose.yaml -f compose.app.yaml up --build
  ```

- **Development does not change**: `docker compose up -d` starts only the finished products, and our programs run with `dotnet run`. `compose.yaml` still holds only finished products, as ADR-0020 decided.
- **It is a Compose project of its own**, `mini-erp-app`, with its own volumes. The database of development is not touched. The encryption keys of the API are in a volume too, beside the database whose secrets they protect ([ADR-0021](0021-e-invoice-submission.md)).
- **The order is part of the file.** The migrator and the simulator start when PostgreSQL is ready, the API when the migrator has ended without an error, and the demo data when the API is ready. PostgreSQL counts as ready when it answers over the network: over its local socket, which the check in `compose.yaml` uses today, it answers already while the scripts that create the roles still run (tried on 2026-12-31). That check changes for development too.
- **The demo data is written at every start.** The program adds what is missing and changes nothing, so a second start does no harm.
- **The images are built on the machine that runs them**, from one Dockerfile with a target for every program. The .NET SDK and Node are only in the stages that build. The programs do not run as root.
- **The programs run as in production, not as in development**: every setting they require is given in the file, and one that is missing stops the program at its start.
- **The simulator shares the network of the API's container** (`network_mode: service:api`), so the API reaches it at `http://localhost:5200`. The API key of a company may leave the computer only encrypted ([ADR-0021](0021-e-invoice-submission.md)), and the API refuses to start with any other `http` address. That rule stays as it is.
- **Keycloak has one public address and one inside the network.** The browser uses `http://localhost:8180` and the containers `http://keycloak:8080`. With `KC_HOSTNAME` set to the first and `KC_HOSTNAME_BACKCHANNEL_DYNAMIC` on, tokens name the same issuer either way (tried on 2026-12-31 with Keycloak 26.8.2).
- **Proof:** CI starts the whole system with this command, and the test in a real browser runs against it.

## Alternatives considered
- **Everything in `compose.yaml`**: the shortest command, `docker compose up`, but development would have to name the containers it wants every time.
- **A profile in `compose.yaml`** (`--profile app`): one file and a shorter command. It would mix our programs with the finished products, and both would share one database volume, while the encryption keys are in different places.
- **The demo data with a command of its own**: the system could start empty, but whoever misses the command sees an empty list.
- **The simulator with an address of its own**: more like the real SEF, but it needs a certificate that the API trusts, or a setting that allows `http` to another computer. Such a setting could be left on where the real SEF is used.
- **Finished images in a registry**: no build, so a faster first start. They would have to be published with every change and could differ from the code beside them. It becomes the better choice if the system is hosted.
- **Images made by the .NET SDK without a Dockerfile**: less to write, but they need the SDK on the machine, which this is meant to avoid.

## Consequences
- The first start downloads and builds everything and takes much longer than the next ones.
- Both ways use the same ports, so only one can run at a time.
- `--build` is part of the command: without it, Compose starts the images of an older version after a `git pull`.
- A new program or a new required setting has to be added in `compose.app.yaml` too. CI fails when it is forgotten, because the system does not start.
- When the container of the API is made again, the one of the simulator has to be too, because it lives in its network. The command above does both.
- A system without the demo data needs that container left out by hand.
- **It is for trying the system on one machine, not for hosting**: Keycloak runs in its development mode, the passwords are in the repository, and there is no HTTPS.
