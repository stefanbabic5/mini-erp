# ADR-0035: Every login to the UI asks for the password

**Status:** Accepted · **Date:** 2026-12-31

## Context
A login makes two sessions: one in `MiniErp.Web` and one at Keycloak ([ADR-0033](0033-login-on-the-server.md)). They do not end together. Keycloak counts its pause from the last renewal of a token, up to 4.5 minutes before the last request, so its limit has to be longer (35 minutes) or a session would end before the promised 30. A restart of `MiniErp.Web` ends only its own sessions, and a logout may find Keycloak not answering. As long as the session at Keycloak lives, a login passes without a password, and the next person at the computer enters as the one before.

ADR-0033 met this by ending the session at Keycloak too, at the logout. That protects only when the request succeeds.

## Decision
- **Every login asks Keycloak for the password** (`prompt=login`), also when Keycloak still remembers the user.
- **The browser cannot remove this.** What a login asks for goes to Keycloak in a request of the server (a pushed authorization request, RFC 9126), and the address in the browser has only its name. A Keycloak that does not support this gets no login.
- The logout still ends the session at Keycloak, for the other programs that use it. When Keycloak does not answer, that is logged, and the logout is complete for the user.
- This changes two things in ADR-0033: who gets in no longer depends on the session at Keycloak, and a login after a restart asks for the password too. The rest of it stays.
- **Proof:** a test that every login asks for it and that the address does not say so; by hand with the real Keycloak, whose session was still alive.

## Alternatives considered
- **End the session at Keycloak whenever one ends here, and remember those it did not confirm**: a user of several programs types the password once. It was built and removed again: the protection depended on a request that can fail, and every review found another case, such as a session forgotten by a restart or a cookie that outlived what was remembered. It would be the better choice in a company where many programs share one login.
- **The same limits at Keycloak and here**: simplest, but the two count from different moments, so users would be logged out after 26 minutes.

## Consequences
- The password has to be typed again after a pause, a restart, and also when the user is logged in to another program of the same Keycloak.
- While the session at Keycloak lives, its page offers only the user of that session. Somebody else has to choose to start the login again there.
- A login while the session at Keycloak lives goes on in that same session, which keeps its beginning. Its longest length in the realm is therefore 24 hours, while `MiniErp.Web` still ends its own after 10. When it does end first, Keycloak refuses to renew the token and the user logs in again.
- After a logout that Keycloak did not confirm, other programs in that browser stay logged in until Keycloak ends the session itself.
