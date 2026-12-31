# ADR-0033: The login is on the server, and the browser gets only a cookie

**Status:** Proposed · **Date:** 2026-12-31

## Context
The UI ([ADR-0032](0032-angular-for-the-ui.md)) needs a logged-in user, and the API takes only access tokens of Keycloak ([ADR-0006](0006-keycloak-for-identity.md)). A token that lives in the browser can be read and taken away by any script that gets into the page (XSS), and then used from anywhere until it expires. So the token stays on the server and the browser gets a cookie.

A cookie brings a risk of its own. The browser adds it to a request by itself, also to one that another site caused (CSRF): a page that the user opens in another tab could release an order in their name.

## Decision
- **A separate program, `MiniErp.Web`, stands between the browser and the API.** It serves the files of the UI, logs the user in at Keycloak and forwards requests under `/api` to the API with the user's access token. It contains no business logic, shares no code with the rest and knows the API only over HTTP. The API stays as it is: it takes tokens and knows nothing about cookies.
- **The login is the OpenID Connect code flow with PKCE**, with a client of its own in the realm, which has a secret. Keycloak's answer comes back in the address (`response_mode=query`), not as the form `POST` that ASP.NET Core asks for by default: that would be a change from another site, which the rule below refuses. After the login the browser is sent only to an address inside the UI, never to one given from outside.
- **The session is in the memory of `MiniErp.Web`.** The cookie holds only its encrypted key. It is `HttpOnly` (no script can read it), `SameSite=Lax`, and `Secure` wherever the UI is served over HTTPS. The cookie is not forwarded to the API.
- **A session ends** after 30 minutes without a request, 10 hours after the login at the latest, at the logout, and when Keycloak no longer renews its token. The logout removes the session at once and ends the one at Keycloak too; without that, the next login would pass without a password.
- **The access token lives five minutes and is renewed on the server**, once per session also when several requests find it expired at the same time.
- **Every request that can change something must carry the header `X-CSRF: 1`**: all methods except `GET` and `HEAD`, the logout included. Without it the answer is `403`, and nothing reaches the API. The value is not a secret. Another site cannot add a header of its own unless the server allows it through CORS, and `MiniErp.Web` never does: the browser sees the UI and the API at one address, so nothing needs it.
- **A request under `/api` without a session gets `401`**, not a redirect to the login page, which a script could not follow. The UI then says that the session has ended and opens the login in a new window, so what the user typed stays on the page. When somebody else, or a user of another company, logs in there, the page is loaded again and nothing of the old one is kept.
- **Scripts may come only from the address of the UI** (Content Security Policy). This is against XSS, from which the header does not protect: a script inside the page can send the header too.
- Forwarding uses YARP, and the login the OpenID Connect handler of ASP.NET Core (both MIT).
- **Proof:** tests of `MiniErp.Web` with a stand-in for the API and Keycloak: no answer to the browser holds a token; a change without the header or without a session never reaches the API; a session does not work after the logout; an expired token is renewed once. The test in a real browser goes through the real login.

## Alternatives considered
Where the login is:
- **In the API**: one program less, but the API would take both a token and a cookie, and every protection would have to be right for both.
- **`oauth2-proxy` (MIT)**: a finished program that many use, with almost no code of ours. It keeps sessions in the cookie or in Redis, forwards the ID token by default while the tenant and the roles are in the access token, and the check against CSRF would move into the API. It would be the better choice for putting a login in front of a program that has none.

Where the session is:
- **In the cookie itself**, encrypted: survives a restart and needs no memory, but a stolen cookie works also after the logout, until it expires.
- **In the database**: survives a restart and allows several copies of the program, for a table, its clean-up and a read on every request.

Against CSRF:
- **A secret value that the UI sends back** (the antiforgery token of ASP.NET Core, which Angular supports): does not depend on CORS staying closed, but it belongs to the user and has to be renewed after every login, or good requests are refused.
- **A check of the `Origin` header**: nothing to do in the UI, but the program has to know its own address in development, in containers and behind a proxy, and a wrong one refuses every change.

Renewing the token:
- **`Duende.AccessTokenManagement` (Apache 2.0)**: does it, also for simultaneous requests. It is one more dependency for one request to Keycloak and a lock.

## Consequences
- **A restart of `MiniErp.Web` ends every session.** Keycloak may still remember the user, so the next login can pass without a password: the restart is not a protection, the limits above are.
- Only one copy of `MiniErp.Web` can run. A second one needs a shared store for the sessions.
- `SameSite` does not tell ports apart: on a developer machine every program on `localhost` counts as the same site, and there the header is the only protection.
- Whoever opens CORS in `MiniErp.Web` removes the protection. A test checks that it stays closed.
- No `GET` of the API may change anything, because it needs no header.
- A screen that asks the API again by itself, for example for the status of an e-invoice, keeps the session alive while nobody works. Such a screen has to stop after a while.
- A user who is disabled in Keycloak can work until the access token expires, at most five minutes.
- Other programs still use the API directly with a token, and the limit of requests per user ([ADR-0029](0029-rate-limit-per-user.md)) works as before.
