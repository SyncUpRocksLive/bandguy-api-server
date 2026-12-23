## Database Design

### Databases

**bandguy** - Primary database maintaining media, band, user/band relations, setlists, etc

**keycloak** - Holds OAuth/OIDC/SAML/etc providers, signin with Google, Realms, emails, configuration.

**webapi** - Any items specific to the Web API Backend. Cookie/Encryption keys. Auth sessions. Audit records

### Migrations

`init/*.sql` only runs on an empty volume and is frozen. Schema changes go in `docker/dbmate/`; `99_seed_mock.sql` is dev-only seed data.