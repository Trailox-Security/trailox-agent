# Trailox Agent

A small, stateless container you run inside your own network. It reads your database's **own
audit and catalog views** with a read-only account you create, and streams the rows to Trailox
over HTTPS, **outbound only, on port 443**. Nothing inbound, no IP allow-list, no VPN, and the
database credentials never leave your network.

Supported databases: **ClickHouse**, **Databricks**, **Amazon Redshift**, **Snowflake**, from
1.8.0 **MongoDB Atlas**, from 1.12.0 **PostgreSQL** (Amazon RDS, Aurora, Azure Database for PostgreSQL and
self-managed), and from 1.16.0
**Oracle** (Amazon RDS for Oracle and self-managed). One agent can read any number of endpoints across them.

## What the agent does

- It runs **only `SELECT` statements**, against the database's built-in audit and catalog views.
  The complete SQL for every engine is in one file per engine under
  [`src/Trailox.Agent/Engines`](src/Trailox.Agent/Engines), and reproduced in
  [`docs/PROTOCOL.md`](docs/PROTOCOL.md).
- It keeps **no state and no buffer**. It asks Trailox which time windows to read, reads each one,
  streams the result straight into a gzip upload, and repeats. If it stops, the next start
  re-reads the same window, so a restart repeats work but never loses data.
- It holds **no logic about what the rows mean**. Classification and analysis happen in Trailox.
- **MongoDB Atlas is the one exception to "rows as the database returned them":** the agent reads Atlas's
  log files, replaces every value in every command by its type (`{"customer": 4957}` becomes
  `{"customer": "?number"}`), and ships one row per minute and group with a count. The values never
  leave your network. It runs no `SELECT` either: it connects to the cluster **only** with the optional
  catalog user, to list databases and collections and their sizes, and never reads a document. See
  [MongoDB Atlas](#mongodb-atlas).
- **PostgreSQL also reads log files:** the server log holds the sign-ins and the DDL, so the agent reads it,
  through the RDS API on Amazon RDS and Aurora or from the log directory on a self-managed server. It ships
  only the connection lines, failed sign-ins and DDL statements, with passwords replaced by `<redacted>`,
  and counts the other lines. From 1.29.0 every statement, in the log or in `pg_stat_statements`, ships as its
  shape only, with every value replaced by `?`, whatever `storeRawQueryText` says. From 1.31.0 a statement the server
  refused for want of a privilege (SQLSTATE `42501`) ships too, as its shape and code only, never the error's message
  or context. See [PostgreSQL](#postgresql).
- **Oracle** text is changed before it ships too: every statement ships as its shape, with every string and number
  replaced by `?`, comments removed and passwords replaced by `<redacted>`, and reads, writes and procedure calls are
  counted per minute and group. Beside its `SELECT`s the agent runs `ALTER SESSION`, on its own session only. See
  [Oracle](#oracle).

## What leaves your network

- The rows of the audit views for the requested windows: statements run, and logins and sessions
  where the database records them (on Snowflake, also the older sessions of a window's statements). See
  each engine below for the exact views.
- Once a day, a catalog snapshot: tables, columns, users and grants. On Databricks (from 1.6.0)
  it also includes the names of the workspace's service principals. On MongoDB Atlas (from 1.9.0) it is
  each database's size, and with the optional catalog user each collection's name, document count and
  sizes. On Snowflake (from 1.11.0) it also includes each user's display name and email, and the
  account's list of credentials (access tokens, key pairs, MFA methods and workload identities: names,
  owners, status and dates, never a secret). On PostgreSQL (from 1.12.0) it also includes the logging
  settings and the statements of `pg_stat_statements`, from 1.29.0 as their shapes (before, as their texts with
  passwords replaced). On Oracle (from 1.16.0) it
  also includes the audit settings and the agent's own limits.
- **Statement text is optional.** With `storeRawQueryText: false` the text is never selected,
  so it never leaves the database. Snowflake and PostgreSQL still send each statement's shape, its text with
  every value replaced by `?`. On PostgreSQL (from 1.29.0) the setting changes nothing: with `true` or `false`
  the agent reads each statement's text inside your network and sends its shape alone, so no statement leaves as
  typed.
- `excludedDatabases` is applied in the `SELECT` itself, and what it leaves out depends on the
  engine:
  - **ClickHouse:** statements that touch those databases. The catalog snapshot still lists them.
  - **Amazon Redshift:** statements, their text and `UNLOAD` records. The per-step detail
    (`sys_query_detail`) and the catalog snapshot still include them.
  - **Snowflake** and **Databricks:** the catalog snapshot only. Statements that touch those
    databases are still shipped.
- Never: table data, credentials, or anything outside the audit and catalog views listed below
  (and, on Databricks, the service principal directory).

## Quick start (docker compose)

1. In Trailox, open **Settings → Trailox Agents → Enrol an agent**. Copy the key; it is shown once.
2. On the same page, generate the setup script for your database and run it. It creates a
   read-only monitoring account (see the per-engine notes below).
3. Save [`deploy/agent.yaml.example`](deploy/agent.yaml.example) as `agent.yaml` next to
   [`deploy/docker-compose.yml`](deploy/docker-compose.yml) and describe your endpoints.
4. Put the agent key and each endpoint's credential in the environment (or a `.env` file), or
   mount them as files:

       TRAILOX_AGENT_KEY=tlx_...
       TRAILOX_CH_PROD_PASSWORD=...

5. `docker compose up -d`. Your endpoints appear under **Database sources** within a minute.

Kubernetes: [`deploy/kubernetes/agent.yaml`](deploy/kubernetes/agent.yaml), or the Helm chart:

    helm install trailox-agent oci://ghcr.io/trailox-security/charts/trailox-agent --version <version> -f values.yaml

The image is `ghcr.io/trailox-security/trailox-agent`, tagged with each release version and with
`1` for the latest 1.x release. The chart runs the agent version it was released with, so
`helm upgrade --version <new>` upgrades the agent; set `image.tag` to run another. `1` moves with each
release, but a machine that has already pulled it keeps that copy: with compose, upgrade with
`docker compose pull && docker compose up -d`.

Every tag serves `linux/amd64` and `linux/arm64` (for example AWS Graviton): Docker and Kubernetes pull
the one that matches the machine, so the same command and chart work on both.

## Configuration

`agent.yaml` (default path `/etc/trailox/agent.yaml`, override with `TRAILOX_CONFIG`). **It never
contains a secret**: credentials are referenced by environment variable or file, so the file can
be committed. Any other value can be written in the file or taken from the environment; see
[Values from the environment](#values-from-the-environment).

| Key | Meaning |
|---|---|
| `gateway` | `https://agent.trailox.io` unless Trailox tells you otherwise |
| `probeIntervalMinutes` | How often each endpoint is re-probed (default 60). An endpoint whose probe failed is re-probed at every check-in until it succeeds |
| `endpoints[].alias` | Short name for the source in Trailox (`[A-Za-z0-9_-]{1,64}`), unique per account |
| `endpoints[].engine` | `clickhouse`, `databricks`, `redshift`, `snowflake` or `mongodb` (1.8.0) |
| `endpoints[].kind` | `cloud` or `onprem`; informational |
| `host`, `port`, `tls` | How the **agent** reaches the database. Meaning per engine below; Trailox never learns them |
| `clusterName` | Engine-specific: the cluster, warehouse or workgroup (see below) |
| `username` | The monitoring account the setup script created |
| `password_env` / `password_file` | Where the credential comes from: an environment variable or a mounted file |
| `catalog_username`, `catalog_password_env` / `catalog_password_file` | MongoDB Atlas only, optional (1.9.0): the catalog user that lists collections and their sizes, and exactly one place its password comes from. See [MongoDB Atlas](#mongodb-atlas) |
| `options` | Engine-specific extras (see below) |
| `collectSessionLog` | Show the source's sign-ins in Trailox (default `true`). With `false`, Trailox shows none: on ClickHouse, Databricks and Redshift the agent is not asked for them, and on Snowflake (`LOGIN_HISTORY`, `SESSIONS`), MongoDB Atlas (connection lines), PostgreSQL (the server log) and Oracle (the audit trail) it still reads them, so that Trailox can show which client and sign-in method each statement came from |
| `storeRawQueryText` | `false` keeps statement text inside your network (default `true`). On PostgreSQL (from 1.29.0) statement text stays inside your network either way |
| `excludedDatabases` | Databases left out of what is shipped; what that covers depends on the engine (see [What leaves your network](#what-leaves-your-network)) |
| `pollMinutes` | How often Trailox collects the database, 1-1440 minutes. Optional; Trailox's default is 10 for ClickHouse and MongoDB, 60 for Databricks and Snowflake, 180 for Redshift. **Used when Trailox first registers the source**: after that its setting in Trailox decides, and Trailox warns when this file differs. **On Snowflake a shorter poll needs a larger daily credit cap** than the setup script sets (6 credits for 60 minutes, 72 for 5), or Snowflake suspends the warehouse. From 1.4.0 |
| `backfillDays` | How far back the first collection reads, 0-365 days (default 30). **Used only when Trailox first registers the source**; changing it later re-reads nothing. From 1.4.0 |

A key written with no value (`tls:`, or `~` or `null`) is a config problem: write a value, or remove
the line to use the default. `endpoints`, `excludedDatabases` and `options` may be left empty. A
value's trailing line breaks are dropped (a YAML `|` block adds one), and any other control character
in a value is a config problem. From 1.5.2; earlier agents read a key with no value as `false`, `0`
or nothing, or stopped with a stack trace.

### Values from the environment

From 1.5.0 any value in `agent.yaml` can come from the agent's environment instead of the file, so a
Helm chart or a compose file can supply it. A value written in the file works as before.

| Written | Result |
|---|---|
| `${NAME}` | The variable's value. When it is not set or empty the agent does not start (exit 2), and names the line, the key and the variable |
| `${NAME:-default}` | The variable's value, or `default` when it is not set or empty |
| `${NAME:-}` | The variable's value; when it is not set or empty the key is left out, so its default applies (a list item is dropped) |
| `$${` | A literal `${` |

    endpoints:
      - alias: prod-cluster
        engine: clickhouse
        host: ${CH_HOST}
        port: ${CH_PORT:-8443}
        clusterName: ${CH_CLUSTER:-}
        username: trailox_monitor
        password_env: TRAILOX_CH_PROD_PASSWORD
        excludedDatabases: ["${CH_EXCLUDED}"]

- A reference can be the whole value or part of one (`ch-${ENV}.internal`), in any value: numbers,
  `true`/`false`, list items and `options`. Keys and comments are never read, so a commented-out block
  may name variables that are not set.
- Inside `[...]` or `{...}` quote it, as above: there an unquoted `{` is YAML syntax.
- `NAME` is letters, digits and `_`, not starting with a digit. Anything else after `${`, such as
  `${NAME:?error}` or a default that contains `${`, is a config problem.
- The variable's content is taken as text: YAML in it is not read, and `${...}` in it is not expanded
  again. Like any value, it loses its trailing line breaks (a value from a file-backed ConfigMap or
  Secret ends in one), and any other control character is a config problem.
- Credentials still come only through `password_env` and `password_file` (and the catalog user's
  `catalog_password_env` and `catalog_password_file`), which are never expanded. The agent key's variable,
  and every variable a `password_env` or `catalog_password_env` names, cannot be used as a value: values
  are reported to Trailox and can appear in error messages.
- Tools that expand `${...}` themselves need it escaped to pass it on: `$${...}` in a Terraform
  template or in a compose file that inlines `agent.yaml`, and a quoted delimiter (`<<'EOF'`) for a
  shell heredoc. Helm does not expand it.
- The environment is read at start: restart the agent after changing a variable.
- Agents before 1.5.0 read `${...}` literally and stop with a config problem.

With the Helm chart, put the references in `config` and the variables under `env` (a value, or
`valueFrom` a ConfigMap or Secret), or list whole ConfigMaps under `extraEnvFrom`, where each key
becomes a variable of exactly that name:

    config:
      version: 1
      gateway: https://agent.trailox.io
      endpoints:
        - alias: prod-cluster
          engine: clickhouse
          host: ${CH_HOST}
          port: ${CH_PORT:-8443}
          password_env: TRAILOX_CH_PROD_PASSWORD
    env:
      - name: CH_HOST
        valueFrom:
          configMapKeyRef: { name: db-endpoints, key: ch_host }
    # or a ConfigMap whose keys are the variables themselves (CH_HOST, CH_PORT, ...):
    # extraEnvFrom:
    #   - configMapRef: { name: trailox-agent-settings }

After changing a ConfigMap or Secret that the variables come from, `kubectl rollout restart
deploy/<release>`.

Environment: `TRAILOX_AGENT_KEY` (or `TRAILOX_AGENT_KEY_FILE`), `TRAILOX_CONFIG`,
`TRAILOX_LOG_LEVEL`, the standard `HTTPS_PROXY`, `NO_PROXY`, `SSL_CERT_FILE`, `SSL_CERT_DIR`, and any
variable `agent.yaml` refers to as `${NAME}`.

Commands: `run` (default), `validate-config`, `healthcheck` (exit 0 when the loop ran in the last
5 minutes), `version`. Exit codes: 2 config invalid, 3 agent key rejected, 4 agent version too old.
Anything else (database or network unavailable) is retried in place with backoff.

**Turning a source off.** A source you turn off in Trailox is left alone by the agent too: from
1.3.3 it is not probed, and nothing is read from it, until you turn it on again. The log says so
once, when it changes. Earlier versions went on probing it, and on Databricks and Snowflake a probe
runs statements, which can start a warehouse. The agent learns that a source is off from the answer
to a check-in, so after a restart every endpoint in `agent.yaml` is probed once before that answer
arrives. To keep the agent away from a database altogether, remove its block from `agent.yaml`.

## Databases

### ClickHouse

Self-managed or ClickHouse Cloud, over the HTTP interface (usually 8443 with TLS).

- **Reads:** `system.query_log`, `system.session_log`, and daily `system.tables`,
  `system.users`, `system.grants`, and (from 1.7) the `readonly`, `allow_ddl` and profile rows of
  `system.settings_profile_elements`, so Trailox can tell which users a readonly setting stops
  from writing. After 1.15 it also reads the rows of the six settings that can keep a statement
  out of `system.query_log` or cut what it records (`log_queries`, `log_queries_min_type`,
  `log_queries_min_query_duration_ms`, `log_queries_probability`, `log_query_settings`,
  `log_queries_cut_to_length`), and whom each profile applies to, from `system.settings_profiles`.
  No grant is added: the setup script's `SHOW SETTINGS PROFILES` reads `system.settings_profiles`.
  From 1.17 it also reads `system.role_grants` daily, the roles each user and each role holds, so
  Trailox can follow a user's privileges through its roles, and `SHOW GRANTS FOR ALL`, so that a
  wildcard grant (`ON db*.*`) can be told from an exact one. The setup script already grants both.
  Every request carries `log_comment=trailox-agent`, and the agent excludes its own reads. Any
  other statement that carries that comment is reported like any other (from 1.12.0).
- **Account:** a `readonly = 2` user with `SELECT` on those system tables; the Agents page
  prints the script.
- **agent.yaml:** `host`/`port`/`tls` = the HTTP endpoint; `clusterName` = the cluster to
  read across all replicas (`default` on ClickHouse Cloud, empty on a single node; a wrong value
  silently reads only part of the cluster); `password_env`/`password_file` = the user's password.
- **Without statement text:** a normalized shape and a hash of the text are sent instead.

### Databricks

A Unity Catalog workspace, through the SQL Statement Execution API over HTTPS.

- **Reads:** `system.query.history`, `system.access.table_lineage`,
  `system.access.column_lineage`, `system.access.audit` (sign-ins, and work on clusters), and daily the
  `information_schema` tables, columns and privileges of your catalogs.
- **Service principal names (from 1.6.0):** Databricks records a service principal by its
  application id only, so once a day the agent also lists the workspace's service principals
  (application id, display name, active) from the workspace directory. Read-only, and no grant
  is needed. See [docs/PROTOCOL.md](docs/PROTOCOL.md) 6b.
- **Work on clusters (from 1.27.0):** Databricks keeps no query history for notebooks and jobs on
  all-purpose or job clusters, so the agent also reads, from the same audit and lineage tables, the
  notebook and job commands (verbose audit logs only), the table and volume credentials, and the
  lineage rows that carry no statement. A command's text, and the error a failed command returns, are
  sent only as their shape, made in the workspace before they leave: values that a known name
  (`password`, `token`, `secret`, ...) or a known shape (a private key, a Databricks, AWS, GitHub or
  Slack token) marks as secret become `<secret>`, then every quoted string, backquoted name, comment
  and number becomes `?` (from 1.28.0). A cell that runs a shell (`%sh`, `!command`, `x = !command`,
  `x = %sx command`) or another magic than `%run`, `%sql` and the language and timing ones (`%pip`,
  `%env`, `%fs`, ...) sends no text at all. With
  `storeRawQueryText: false` the query removes both in the workspace, so neither is sent. Trailox
  asks for this work only with the sign-ins, so `collectSessionLog: false` turns it off too. No new
  grant is needed. See [docs/PROTOCOL.md](docs/PROTOCOL.md) 6b.
- **Who reaches each table (from 1.20.0):** once a day the agent also reads:
  - the catalog privileges and the owners of catalogs, schemata and tables;
  - the workspace directory: users, service principals, and groups with their members;
  - for groups that do not show their members to this principal, Unity Catalog's effective permissions.

  All of it is read-only. Unity Catalog shows a principal every grant on a catalog only with `READ METADATA` on it
  (or on the metastore); without it the grants read are partial. See [docs/PROTOCOL.md](docs/PROTOCOL.md) 6b.
- **Account:** a service principal with an OAuth secret that only the agent holds. It needs
  `USE CATALOG` on `system`; `USE SCHEMA` and `SELECT` on `system.query`, `system.access` and
  `system.information_schema`; `BROWSE` on each catalog to inventory; and `CAN USE` on the SQL
  warehouse.
- **agent.yaml:** `host` = the workspace hostname; `clusterName` = the SQL warehouse id
  (16 hex characters); `username` = the principal's application id; `password_env`/`password_file`
  = its OAuth secret. `port`/`tls` are ignored (HTTPS 443).
- **Statement text** is shown as `<REDACTED>` by Databricks unless the principal is in
  `databricks_pii_access`. The agent detects this and reports it, and then no text is stored.
  `excludedDatabases` here means catalogs; `system`, `samples` and `__databricks_internal` are
  always excluded.

### Amazon Redshift

A provisioned cluster or Serverless workgroup, over the Postgres wire protocol (5439, TLS required).

- **Reads:** `sys_query_history`, `sys_query_text`, `sys_query_detail` (scan and write steps
  only), `sys_unload_history`, `sys_connection_log`, and daily `svv_table_info`,
  `svv_all_columns`, `pg_user` and `svv_relation_privileges`. From 1.18 also daily who holds which role or
  group (`svv_user_grants`, `svv_role_grants`, `pg_group`) and the grants beyond `svv_relation_privileges`
  (`svv_system_privileges`, `svv_schema_privileges`, `svv_database_privileges`, and the owners in `pg_tables` and
  `pg_views`). `sys:monitor` covers them: no grant is added.
- **Account:** a database user with the `sys:monitor` role; the password stays with the agent.
- **agent.yaml:** `host` = the cluster or workgroup endpoint; `port` 5439; `clusterName` = the
  cluster identifier or workgroup name (descriptive); `username`; `password_env`/`password_file`;
  `options.database` = the database to sign in to (default `dev`).
- The cluster needs no public endpoint: the agent runs inside your VPC. A paused Serverless
  workgroup is resumed by the agent's first read.

### Snowflake

Through the Snowflake SQL API over HTTPS, as a key-pair service user.

- **Reads:** `SNOWFLAKE.ACCOUNT_USAGE.QUERY_HISTORY`, `ACCESS_HISTORY`, `LOGIN_HISTORY`,
  `SESSIONS`, and daily `TABLES`, `COLUMNS`, `USERS`, `GRANTS_TO_ROLES` and (from 1.11.0) `CREDENTIALS`.
  `CREDENTIALS` needs no further grant: `SNOWFLAKE.SECURITY_VIEWER` covers it. From 1.18 also daily
  `GRANTS_TO_USERS`, and the role rows of `GRANTS_TO_ROLES`, so a user's privileges can be followed through its
  roles; `SNOWFLAKE.SECURITY_VIEWER` covers them too. Never `BIND_VALUES`, the
  values a statement was run with (from 1.15.0; before, they were sent with the statement text).
- **Account:** a `TYPE = SERVICE` user with a key pair you generate. The private key stays with
  the agent; Trailox never sees either half. Its role needs the `SNOWFLAKE.GOVERNANCE_VIEWER`,
  `SNOWFLAKE.SECURITY_VIEWER` and `SNOWFLAKE.OBJECT_VIEWER` database roles and `USAGE` on a
  warehouse. The setup script also caps that warehouse's daily credits with a resource monitor, sized for
  the poll interval: 6 credits a day at the hourly default (see `pollMinutes`).
- **agent.yaml:** `host` = the account identifier (`myorg-myaccount`; Snowsight's `myorg.myaccount` is read
  the same from 1.15.0, and a legacy `locator.region[.cloud][.privatelink]` works too); `clusterName` = the
  warehouse; `username` = the service user; `password_file` (or `password_env`) = its
  unencrypted PKCS#8 PEM private key; `options.role` = the role (default `TRAILOX_MONITOR`).
  `port`/`tls` are ignored (HTTPS 443).
- Every read resumes the warehouse (60-second minimum billing), so reads are scheduled hourly by
  default. Enterprise Edition or higher is required for table and column attribution
  (`ACCESS_HISTORY`). From 1.15.0, a read that runs into a time limit (the agent's own 30 minutes per
  statement, or a lower statement timeout of the warehouse, the user or the account) is asked for again
  over a shorter window.
- From 1.15.0, the access history and sessions are read for the statements that ended in each window. A
  statement that ran for hours still gets its tables and columns (up to a day), and a statement in a
  session that opened long before gets its application. The access read goes back to a minute before
  the window's first statement started (a day at most). The sessions read has no time bound for those
  older sessions, so it may read the whole `SESSIONS` view, a year of sessions, each window.

### MongoDB Atlas

A dedicated Atlas cluster (M10 or larger), through the Atlas Administration API over HTTPS. From 1.8.0.
The agent connects to the cluster itself **only** with the optional catalog user (from 1.9.0), to list
databases and collections and their sizes; it never reads a document. Without that user it never
connects to the cluster.

- **Reads:** each member's server log and audit log files (for a sharded cluster, its `mongos`
  routers'), the project's events, and daily the database users, custom roles and IP access list.
  Atlas keeps log files 30 days. Daily from 1.9.0, each database's size as Atlas measures it on the
  cluster's primaries (each shard's, on a sharded cluster).
- **What leaves your network:** per minute and group, a count, the query's **shape** (every value
  replaced by its type), the user, client address, namespace and result, and the metrics of slow
  queries; one row per connection and sign-in (user, client address, application and driver); failed
  sign-ins per minute and connection; project events; the catalog snapshot. Never a value from a
  command, a document, or the error text of a failed sign-in.
- **Account:** an Atlas service account with **Project Read Only** and **Project Cluster Log Viewer**
  on the project (Project Read Only alone when the logs come from S3, below). Neither can read a document
  or change access. If the service account has an API access list, add the agent's outbound address to it:
  Atlas checks it even when your organization does not require one.
- **agent.yaml:** `host` = the project id (24 hex, Project Settings); `clusterName` = the cluster's name;
  `username` = the service account's client id; `password_env`/`password_file` = its secret.
  `port`/`tls` are ignored (HTTPS 443).
- **Collections (optional, from 1.9.0):** to list each collection with its document count and sizes,
  add a catalog user. Without one, Trailox shows database sizes only.
  1. In Atlas, a custom role (for example `trailoxCatalog`) with exactly four actions on all databases:
     `listDatabases`, `listCollections`, `collStats` and `dbStats`. These are enough, and none of them
     can read a document. Add each through the action list's search box: ticking a group heading adds
     every action of that group.
  2. A database user (for example `trailox_catalog`) with only that role, restricted to the cluster.
  3. The agent's outbound address on the project's IP access list (Network Access), or a PrivateLink
     path from the agent to the cluster. The log reading never needed one; this does.
  4. In `agent.yaml`: `catalog_username` and exactly one of `catalog_password_env` or
     `catalog_password_file`.

  The agent then connects over TLS as that user (application name `trailox-agent/<version> catalog`),
  once a day to run `listDatabases`, `listCollections` and `$collStats` (counts and sizes from
  metadata), and at each probe to run `connectionStatus`. Never `find`, and never a document. The probe
  reports a `catalog` check: `ok`; `warn` when the user's role also allows reading documents (`find`)
  or changing anything, which the agent never does but should not be granted; `fail` when the agent
  cannot connect or sign in, which leaves the logs unaffected. Trailox reports that user as the source's
  monitoring user, so its own sign-ins and commands are shown as Trailox's own. At most 10,000
  collections a day; past that the list says it is incomplete.
- **Logs from your Atlas S3 export (optional, from 1.10.0):** if you already export the cluster's logs to S3
  with Atlas's log integration (Project Owner sets it up; M10+ on MongoDB 7.0+; log types Mongod and Mongod
  Audit, or Mongos and Mongos Audit for a sharded cluster), the agent can read them from your bucket instead
  of downloading them from Atlas: `options: { log_source: s3, s3_bucket: <bucket>, s3_region: <its region>,
  s3_prefix: <the integration's prefix> }`. The agent reads the bucket as its own AWS identity, from the AWS
  SDK's default chain: on Kubernetes, IRSA or EKS Pod Identity (`serviceAccount` in the chart). That identity
  needs `s3:ListBucket` on the bucket for `<prefix>/<clusterName>/` and `s3:GetObject` on the objects under
  it, plus `kms:Decrypt` when the bucket uses SSE-KMS; no AWS secret goes in `agent.yaml`. The export starts
  where its live objects start: the hours it backfills when first enabled are not read. **The export is
  uncompressed**, about 19 times the bytes of the API's gzip files: run the agent in the bucket's region,
  where S3 reads carry no transfer charge.
- **Coverage:** with Atlas auditing off, Trailox sees sign-ins, slow queries and project changes. Every
  operation needs auditing on with "audit authorization successes"; Trailox generates the filter, and
  you apply it in Atlas.
- **Your Activity Feed:** Atlas records each log download as an event, about 860 a day for a
  3-member cluster. Trailox does not ship those events back.
- **Resources:** reading a busy cluster's audit log is CPU work. Give the agent **1 CPU** for MongoDB
  sources (`resources.limits.cpu: 1` in the chart); memory stays at 512Mi. From the S3 export a line costs
  about 2.3 times as much CPU (it is parsed twice and its keys come in any order): measured with Full
  audit, 1 CPU keeps up with about 75,000 operations a second and 500m with about 44,000. A busier cluster
  is cheaper to read through the Admin API.

### PostgreSQL

PostgreSQL 13 or later, from 1.12.0: Amazon RDS and Aurora, whose server log the agent reads through the RDS API;
from 1.22.0 Azure Database for PostgreSQL flexible server, whose server log the agent reads from Azure's log download,
from Log Analytics or (from 1.30.0) from a storage account; or a self-managed server, whose log directory is mounted
read-only into the agent.

- **Reads:**
  - the server log, for sign-ins (`log_connections`, `log_disconnections`), failed sign-ins and DDL
    (`log_statement = 'ddl'`). On RDS and Aurora through `DescribeDBLogFiles` and `DownloadDBLogFilePortion`:
    no CloudWatch export is needed. On Azure from the server log download, through Azure Resource Manager, or from
    Log Analytics or a storage account, where a diagnostic setting sends it. On a self-managed server from the log
    directory, where the server writes it;
  - at most every 15 minutes, the counters of `pg_stat_statements` without their text (`showtext := false`),
    on each server;
  - from 1.29.0, when Trailox asks for them, the read counters of each table (`pg_stat_user_tables`, and
    `pg_stat_user_indexes` per table), on each server and in each database: names and numbers, never a row;
  - daily: tables (sizes from the planner's `relpages`, never a size function), columns (1,000 tables per
    statement), roles and their memberships, grants, the logging settings of each server, and the statement
    texts of `pg_stat_statements`, read to send their shapes. From 1.24.0 each role also carries what Azure's
    Microsoft Entra label says of it (below).
- **What leaves your network:** connection lines (user, database, client address and port, application),
  failed sign-ins with the server's detail (the `pg_hba.conf` line that matched, or that the role does not
  exist), on Azure (from 1.24.0) Azure's own line for a Microsoft Entra sign-in, DDL statements as their command
  (`CREATE TABLE`) and shape, the shapes of the statements of `pg_stat_statements`, and per window one row that
  counts the other lines it read. Passwords in any text (`PASSWORD '...'`, password verifiers, connection
  strings) are replaced by `<redacted>` before anything is sent. Never application error text or a statement's
  parameters.
  - **No statement leaves as typed (from 1.29.0),** with `storeRawQueryText` true or false. A statement's shape
    is its text with every string and number replaced by `?` and comments removed. Before 1.29.0, with
    `storeRawQueryText: true`, a statement in the log and the statements of `pg_stat_statements` shipped as typed,
    with passwords replaced. With `storeRawQueryText: false` the agent now reads the texts of `pg_stat_statements`
    too, once a day, to send their shapes.
  - The agent reads a text as PostgreSQL reads it. Where it cannot tell how PostgreSQL read a text from some
    point on (a text cut by its reader, a string with a backslash whose end depends on
    `standard_conforming_strings`, a dollar-quote tag with a byte that is not UTF-8), the shape ends there with
    `?`. A text that shows it was not read as the server wrote it (a `)` that closes nothing, a string that never
    ends in a text that is not cut, a first word that starts no statement) ships nothing: in the log it is counted,
    from `pg_stat_statements` it sends no row. A statement that a function wrote to the log (`RAISE LOG`, a record
    with a `CONTEXT`) is counted too.
  - In the log file only the record's own lines are read: PostgreSQL starts each further line of a record with a
    TAB. A line with neither the prefix nor a TAB ends the record before it: it and the lines after it, up to the
    next record, are counted and join none.
  - A shape keeps names, so a value written as a name stays: a table, role or setting named after a person, a
    quoted alias (`AS "..."`), a value typed without its quotes (PostgreSQL reads it as a column name). See
    [docs/PROTOCOL.md](docs/PROTOCOL.md) for the whole rule.
- **Account:** a role with `LOGIN`, `CONNECTION LIMIT 2`, and membership in `pg_read_all_stats` and
  `pg_read_all_settings`, and nothing else. The agent's sessions run with `statement_timeout` 30 s,
  `lock_timeout` 1 s and read-only transactions, and use one connection at a time.
- **Sign-in:** SCRAM-SHA-256 only. The agent refuses a server that asks for the password in clear text or as MD5, or
  that lets it in without one, before the password is sent: set the role's password as SCRAM and use `scram-sha-256`
  in `pg_hba.conf`. With `tls: true` the connection is encrypted and the sign-in uses channel binding
  (SCRAM-SHA-256-PLUS), so a machine between the agent and the server cannot pass it on; the agent does not check
  the server's certificate. Point the agent at the server itself, not at a connection pooler. On Azure the agent can
  sign in with its Microsoft Entra identity instead (from 1.23.0, below).
- **agent.yaml:** `host`/`port`/`tls` = the primary's address; `username` and its password (on Azure, or
  `options.azure_sign_in: entra` and no password);
  `options.log_source` = `rds_api`, `azure_files`, `azure_log_analytics`, `azure_storage`, `azure_event_hub` or `file`. With `rds_api`: `options.instances` = the instance identifiers,
  primary first, each `id` or `id=host`, and `options.rds_region`. A replica's host is derived only when `host` is
  the primary's RDS instance endpoint; with an address, a CNAME or an Aurora cluster endpoint, name each replica's
  host (`id=host`). A server the agent cannot reach is skipped, and the others are read.
  With `azure_files`: `options.azure_subscription` (the subscription id), `options.azure_resource_group` and
  `options.azure_server` (the server's name, the first label of its host). With `azure_log_analytics`: the same
  three, and if needed `options.azure_workspace_id` (query that workspace, not the server's own rows) and
  `options.azure_log_table` (`PGSQLServerLogs` or `AzureDiagnostics`; by default the one that holds the server's rows).
  With `azure_storage` (from 1.30.0): the same three, `options.azure_storage_account` (the storage account's name) and
  if needed `options.azure_storage_container` (by default `insights-logs-postgresqllogs`, the one a diagnostic setting
  writes). With `azure_event_hub` (from 1.31.0): the same three, `options.azure_event_hub_namespace` (the Event Hubs
  namespace's name, or its host), `options.azure_event_hub_consumer_group` (a consumer group of the agent's own) and if
  needed `options.azure_event_hub` (by default `insights-logs-postgresqllogs`, the hub a diagnostic setting makes when it
  names none), `options.azure_event_hub_transport` (`amqp`, the default, on port 5671, or `websockets` on 443) and
  `options.azure_event_hub_read_kb_per_second` (64 to 1048576, by default 512).
  With any Azure source, from 1.25.0, `options.instances` = the primary's `azure_server` first, then each read
  replica's server name, each `name` or `name=host` (the replica's host is the primary's with its name as the first
  label, unless given); see Azure read replicas below.
  With `file`: `options.log_directory` = where the log directory is mounted in the container. `options.database`
  = where the agent signs in for the counters (default `postgres`).
- **Amazon RDS and Aurora:** in a custom parameter group, `log_connections`, `log_disconnections`,
  `log_statement = ddl`, `log_rotation_age = 10` and `log_filename = postgresql.log.%Y-%m-%d-%H%M`. The agent's AWS
  identity (IRSA or EKS Pod Identity on Kubernetes, an instance profile, or `AWS_*` variables) needs
  `rds:DescribeDBLogFiles` and `rds:DownloadDBLogFilePortion` on each instance, nothing else. Reading the log costs
  the instance some CPU, so the agent reads only the files of each window, at most 4 calls a second (2 while it
  catches up). With hourly files a window reads up to 3.5 times what the server wrote; daily files are refused.
  RDS keeps log files for `rds.log_retention_period` (3 days by default, 7 at most): a longer outage loses the gap.
- **Self-managed:** `logging_collector = on` (one restart), the log in a directory of its own that the agent's group
  can read (mode 2750, `log_file_mode = 0640`, then one `pg_rotate_logfile()`), `log_destination = jsonlog`
  (`csvlog` on 13 and 14), `log_timezone = UTC` and `log_rotation_age = 10min`. Mount the directory read-only and
  run the agent with its group: `group_add` in compose, `logVolume` and `supplementalGroups` in the chart. On the
  database host, `network_mode: host` lets the agent reach a server that listens on `localhost`.
- **A log that is already written** (from 1.22.0), for one that another reader already uses: mount its directory as
  it is (Debian's `/var/log/postgresql`, with the group that can read it, `adm` there). The agent reads stderr files
  in their own `log_line_prefix`, whatever it is, from where each window begins (a daily file, or one named with no
  time, is not read from its start), and with the logging collector off it reads the files that hold the server's
  stderr. Nothing of the server's logging needs to change; `log_timezone` must still be UTC.
- **A line's user** (from 1.22.0): from `%u` in the prefix; with none, from the line's session (`%c`, Azure's
  default `%t-%c-`) or process (`%p`, PostgreSQL's default `%m [%p] `) and that session's sign-in line. A session
  that signed in before the window is looked for in the log before it: its session id says when it began; a process
  is looked for up to 2 hours back. A prefix with none of `%u`, `%c` and `%p` names no one: its statements count as
  unread. ⚠ PostgreSQL writes a client's names into stderr lines as they are, so where the prefix writes `%a`, or a
  refused client's `%u` or `%d`, before more of the prefix, a client can put a line of its own inside the name, and a
  newline in a refused client's user name starts a line of its own in any stderr file. The agent counts a line it
  finds forged so as unread; csvlog and jsonlog quote the names, and Azure's download writes a newline as `\n`.
- **Azure Database for PostgreSQL flexible server** (from 1.21.0): the probe reports the platform `azure`. Azure's
  own role `azuresu` and its databases `azure_sys` and `azure_maintenance` are left out of the counters, the statement
  texts and the catalog. Azure ships `pg_stat_statements.track = none`, which records nothing: set it to `top` in the
  server parameters. From 1.22.0 the agent reads the server log with `log_source: azure_files`: set the server
  parameters `logfiles.download_enable = on` and `logfiles.retention_days` (at most 7; a longer outage loses the gap),
  and `log_statement = ddl` (sign-ins and disconnections are logged by default). The agent's Azure identity, its
  managed identity first (workload identity on AKS), else a service principal in `AZURE_TENANT_ID`, `AZURE_CLIENT_ID`
  and `AZURE_CLIENT_SECRET` (or `AZURE_CLIENT_CERTIFICATE_PATH`), needs a role with only
  `Microsoft.DBforPostgreSQL/flexibleServers/logFiles/read` on the server: the list gives each file's signed link,
  which the agent reads in ranges, only the part of each hourly file that holds the window. Azure adds to the newest
  file every few minutes, so a window is read once a line past its end is there.
  With `log_source: azure_log_analytics` (from 1.22.0) the agent reads the rows a diagnostic setting already sends to
  Log Analytics (category `PostgreSQLLogs`; destination table "Resource specific", `PGSQLServerLogs`, or the legacy
  `AzureDiagnostics`): nothing new on the server, and no second copy. Rows reach Log Analytics 2 to 6 minutes after
  they are written (the download up to 25), so a window is read once a row 5 minutes past its end is there. The agent's
  Azure identity needs a custom role with only `Microsoft.Insights/logs/*/read`, assigned on the server: it reads that
  server's own logs and nothing of any other resource, in whatever workspace they are (Azure refuses a role that names
  one table). With `azure_workspace_id` it needs, on the workspace, a custom role with
  `Microsoft.OperationalInsights/workspaces/read`, `workspaces/query/read` and `workspaces/query/PGSQLServerLogs/read`
  (or Log Analytics Reader): it reads that table only, but every server's rows in it, and with `AzureDiagnostics`, the
  table every resource's legacy diagnostics share, every resource's. ⚠ Azure leaves out of both its sources
  a record longer than about 64 KB: a 70,000-character DDL statement was in neither, a 10,000-character one in both.
  With `log_source: azure_storage` (from 1.30.0) the agent reads the blobs a diagnostic setting already sends to a
  storage account (category `PostgreSQLLogs`; Azure writes them to container `insights-logs-postgresqllogs`, one append
  blob an hour for each server): nothing new on the server. Each blob line is the record Log Analytics holds as a row,
  and the agent makes it the same line (measured: the same hours read from both held the same records). Records reach
  their blob about once a minute, 1 to 2½ minutes after they are written, so a window is read once the server's first
  record after it was written 3 minutes ago, in whichever hour's blob it is. The agent's Azure identity needs Storage Blob Data Reader on the container (or the account),
  and the account's network rules must let the agent in. The role reads every blob in the container, every server's
  that sends there; the agent reads only the server's own records. It cannot write, delete or lease a blob, so it takes
  nothing from another reader of the same blobs. The account keeps the blobs for its lifecycle rules, or for good
  without one, so a window can be read as far back as they go. ⚠ The lines a server writes just before it stops reach
  the account only when it starts again: a window that ended within the hour with no record after it waits, and an
  older one fails with what to check, and is read when it is asked for again after the server starts.
  With `log_source: azure_event_hub` (from 1.31.0) the agent reads the events a diagnostic setting already streams to an
  event hub (category `PostgreSQLLogs`), as a SIEM's connector does: nothing new on the server. Each event is
  `{"records": [...]}`, each record the one a storage account holds as a line, and the agent makes it the same line
  (measured: a 5-minute and a 20-minute window read from a hub and from Log Analytics held the same 89 and 389
  records). The hub took each record 67 to 128 s after it was written, in events about once a minute that each hold
  the minute before, spread over the hub's partitions, so the agent reads every partition together and merges the
  server's records in order of their time, holding only a few minutes of them (128 MB at most); a window is read once
  a record of the server after it was written 3 minutes ago. A window is never read in part: it fails when the hub
  dropped events of it while it was read, or took a record more than 3 minutes after it was written. The agent reads in a consumer group of
  its own (`azure_event_hub_consumer_group`): give it one. It reads as a reader that owns no partition, so it can never
  take one from another reader: in a group where a reader owns the partitions, as a SIEM's connector often does, Azure
  refuses the agent's reader (measured), not the owner's, and the probe says to give the agent a group of its own. It
  keeps no checkpoint and consumes nothing: every reader of a hub reads every event. Its Azure identity needs the role
  Azure Event Hubs Data Receiver on the hub (or its namespace), and no key; the namespace's network rules must let the
  agent reach it on port 5671 (AMQP), or 443 with `azure_event_hub_transport: websockets`. The role reads every event of
  the hub, every resource's that streams there; the agent reads only the server's own records. A hub holds what every
  resource sends it, so a window reads the hub's events of its stretch, whoever's, and each instance reads them again:
  the reads are paced to `azure_event_hub_read_kb_per_second` (512 by default), because every reader of the hub shares
  its egress (2 MB/s for each throughput unit), the SIEM's too. ⚠ A hub keeps events for its retention only (1 day on
  Basic, up to 7 on Standard): a window older than that cannot be read, and fails as gone, never as the part that is
  left. ⚠ Basic has only the consumer group `$Default`: if another reader uses it, the agent needs a hub on Standard.
- **Azure read replicas** (from 1.25.0): a read replica is a server of its own, with its own address and its own log.
  The reads, sign-ins and schema changes clients make on it, through its own name or a virtual endpoint's `.reader.`
  address, are written to the replica's log only, so a source of the primary alone does not see them. List each replica
  in `options.instances` after the primary (`az postgres flexible-server replica list -g <group> -n <primary> --query
  "[].name"` names them): the agent reads each one's log as it reads the primary's, signs in to each for the counters,
  settings and statement texts, and ships its rows under the replica's name, within the same source, so a role known
  on the primary is known on the replica. For each replica (measured on PostgreSQL 17):
  - nothing to run in SQL: the role, its grants and limits, its Microsoft Entra mapping, every role's settings
    (`pgaudit.log` on a role included) and the extensions are the primary's, by replication, and the replica refuses
    the setup's statements (read-only);
  - its server parameters are the primary's when it is made, but a parameter changed on the primary later is not
    copied: set `pg_stat_statements.track`, pgaudit and `log_statement` on each replica as on the primary. Microsoft
    Entra authentication with the primary's Entra admins is copied too (it reads Disabled for the first minutes after
    the replica is created);
  - not copied: its firewall rules (allow the agent's address on the replica too) and its diagnostic settings (with
    `azure_log_analytics`, `azure_storage` or `azure_event_hub`, give the replica a diagnostic setting of its own for `PostgreSQLLogs`: it sends the lines
    written from when it starts, about 20 minutes after it is made, and none from before); and the agent's
    Azure identity needs its log role on the replica too (the same custom role, at the replica's scope; with
    `azure_storage`, the container's role already reads the replica's blobs, and with `azure_event_hub`, the hub's role
    its events, when its setting streams to the same hub);
  - ⚠ a new replica's log download also lists a copy of the primary's log of the hour it was made, up to the moment it
    was made (a file of the same name as the replica's own): the agent skips a replica's line that the primary wrote in
    the same window, so that stretch ships once, as the primary's.

  Azure's high-availability standby serves no client and is never listed: it is not a read replica.
- **Microsoft Entra sign-in on Azure** (from 1.23.0), for a server whose authentication is "Microsoft Entra
  authentication only", or "PostgreSQL and Microsoft Entra authentication": `options.azure_sign_in: entra`, with
  `log_source` `azure_files`, `azure_log_analytics`, `azure_storage` or `azure_event_hub`, and no `password_env` or `password_file`. The agent signs in as
  `username` with an access token of its Azure identity, the same one that reads the log, for
  `https://ossrdbms-aad.database.windows.net/.default`, asked for when a connection opens and kept until 5 minutes
  before it expires (about an hour). 🔒 The token goes as a clear-text password, where channel binding does not apply,
  so the agent sends it only inside TLS with the server's certificate verified against `host` by the system's CA store
  (`verify-full`; the image's bundle holds the roots Azure's certificates chain to), only to a host that ends in
  `.postgres.database.azure.com` (the server's own name, never an address), and only to a server that asks for a
  password; `tls: true` is required. A Microsoft Entra admin of the server maps the role to the identity, signed in to
  database `postgres` with their own token, then gives it the limits and grants of a password role:

      SELECT * FROM pgaadauth_create_principal_with_oid('trailox_monitor', '<object id>', 'service', false, false);
      ALTER ROLE trailox_monitor CONNECTION LIMIT 2;
      GRANT pg_read_all_stats, pg_read_all_settings TO trailox_monitor;

  The object id is the service principal's (its Enterprise application's Object ID) or the managed identity's
  (principal) id; the role name is yours to choose. A server that does not know the role as an Entra one asks for a
  SCRAM password instead, and the agent sends nothing. A refused token stops the agent signing in, as a rejected
  password does, and the probe's error names the SQL with the object id the token carries; a token kept from before
  that is refused (it may have expired by the server's clock) is first replaced once.
- **Microsoft Entra roles and sign-ins on Azure** (from 1.24.0), with no grant and no Microsoft Graph permission:
  - each role of `catalog_users` carries its Microsoft Entra type (`user`, `service` for a service principal or managed
    identity, `group`), its object id, and whether it is the server's Entra admin, asks for MFA, or was made by group
    sync. They come from the label Azure keeps on each Entra role (`pg_catalog.pg_shseclabel`, which every role may
    read), matched on the role's oid. The label's tenant id is never read out of it. A role with no such label, and every
    role on any other server, has none of them;
  - `catalog_settings` also ships `pgaadauth.enable_group_sync` (by that name only: Azure's other `pgaadauth.`
    settings hold the tenant id and Azure's endpoints). With group sync on, Azure makes a role for each member of a
    mapped Entra group, and those roles' memberships are in `catalog_users`;
  - the server log's `Microsoft Entra ID connection authorized: ...` line, which Azure writes before PostgreSQL's own
    sign-in lines, ships whole, with the role signed in to as its user. It names whose token it was: under an Entra
    group's role, the member (`UPN`, `token_oid`) that PostgreSQL's own lines do not name. 🔒 Any signed-in user can
    write the same text (`RAISE LOG`), so the agent ships it only from Azure's log, where it comes within its session's
    sign-in (before the sign-in lines, within a minute of the session's start) and from no function; any other copy
    counts as forged, and one whose session's start is not in the log as `entra_unverified`. With a `log_line_prefix`
    that writes `%u`, no session is followed: the line ships when it names that user, and the probe warns about
    `log_error_verbosity = terse`, which leaves a function's copy without the CONTEXT that tells it apart.
- **Microsoft Entra group members from Microsoft Graph** (from 1.24.0, opt-in, off by default):
  `options.entra_group_members: graph`, with `log_source` `azure_files`, `azure_log_analytics`, `azure_storage` or `azure_event_hub`. Once a day, for each
  role the server labels as a Microsoft Entra group, the agent reads that group's members, nested groups' members
  included, from Microsoft Graph (`GET /v1.0/groups/{id}/transitiveMembers`), as its Azure identity with an
  application token for `https://graph.microsoft.com/.default`, and ships them in `catalog_entra_group_members`.
  This lists a group's members where PostgreSQL cannot: while `pgaadauth.enable_group_sync` is off. It reads only
  the groups the server maps, and ships each member's object id, type (user, service principal, group...), display
  name and UPN. 🔒 It needs Microsoft Graph application permissions, and both reach the whole tenant:
  - `GroupMember.Read.All` (required) reads the membership of **every group in the tenant**;
  - `User.ReadBasic.All` (optional) gives users' names and UPNs, and reads **every user's basic profile in the
    tenant**. Without it, a user member comes with its object id only.

  Neither can be narrowed to some groups, and an administrator of the tenant must consent to each. For a managed
  identity, assign them to its service principal with Microsoft Graph PowerShell or the Graph API; the portal's API
  permissions page is for app registrations only. A new permission can take up to a day to reach its token.
  A group whose membership is hidden needs `Member.Read.Hidden` too, else it ships as `denied`; a group Graph fails to
  answer ships as `failed`, and the others are still read. The probe's `entra_group_members` check names a missing
  permission, and waits on Graph for a minute at most.
- **The probe's checks:** `entra_sign_in` (with `azure_sign_in: entra`: the identity the token was issued to), `role`,
  `logging`, `lc_messages` (the agent reads English log messages), `log_timezone`
  (UTC), `logging_collector` (self-managed, when no log file is found), `pg_stat_statements` (created, and
  `pg_stat_statements.track` not `none`), `log_error_verbosity` (where pgaudit is loaded, or on Azure with a prefix that writes `%u`: not `terse`), `instances`
  (each replica answers), `replicas` (every replica streaming from the primary is listed; on Azure from 1.25.0, every
  read replica, and never the high-availability standby, whose two connections also stream), `log_files`,
  `log_analytics` (the server's rows in the last day), `storage_logs` (the server's hourly blobs in the last day; one
  of each per server listed) and
  `log_line_prefix` (the prefix, which of `%u`, `%c` and `%p` it
  lacks, and how a line's user is found), each `ok`, `warn` or `fail` with what to change.
- **A rejected password:** the agent stops signing in to that source, for its probe and its tasks, until it
  restarts, so it never fills your log with its own failed sign-ins. Fix the password, then restart the agent. The
  same for a refused Microsoft Entra token: map the role to the identity, then restart the agent.

### Oracle

Oracle 19c or later, from 1.16.0: Amazon RDS for Oracle and self-managed servers, one source for each PDB or non-CDB.
The agent signs in with a user of its own and reads everything over SQL: no AWS identity, no Oracle client, no wallet.

- **Reads:**
  - the unified audit trail, `AUDSYS.UNIFIED_AUDIT_TRAIL`, one window at a time by `EVENT_TIMESTAMP_UTC`, the only time
    column that uses the trail's partitions. What it holds is what your audit policies write: failed sign-ins and
    security changes with the default policies, and with the `TRAILOX_*` policies of the setup script, sign-ins,
    sign-offs, DDL, grants, and the reads and writes you choose to audit;
  - daily: users (`DBA_USERS`), grants, tables (sizes from the optimizer's statistics) and columns (1,000 tables per
    statement) of the schemas Oracle does not maintain, and your audit settings;
  - on each probe, the dictionary's facts about the trail: never a count of it.
- **What leaves your network:** one row per audit record, with who, from where, what, on which object and with what
  result, except the agent's own successful reads. A sign-in or sign-off by the agent's user, a change made with it, or
  a failed sign-in against it is shipped, and so is anything done as that user through a proxy. Of a statement's text, at
  most its first 4,000 characters are read, and they ship as its shape: every string and number replaced by `?`, comments
  removed, passwords replaced by `<redacted>`. That goes for DDL and stored code too, so no value and no password written
  as a string leaves your network, however it was spelled. Reads, writes and procedure calls are also grouped per
  minute. `SQL_BINDS` is never read. With `storeRawQueryText: false` no statement text is read at all (Data Pump's own
  parameters are still shipped: they say what a job exported). A failed sign-in ships the user name as typed, so a
  password typed into that field ships with it.
- **Account:** a user with `CREATE SESSION`, `SELECT` on the views the setup script lists one by one (never `SELECT ANY
  DICTIONARY`, `SELECT_CATALOG_ROLE` or `AUDIT_ADMIN`), and a profile with `SESSIONS_PER_USER 2`, `CPU_PER_CALL`,
  `LOGICAL_READS_PER_CALL` and `IDLE_TIME`. `RESOURCE_LIMIT` must be `TRUE`, or the server enforces none of them. Each
  call on the server, a fetch as much as an execute, has 60 seconds, or for the audit poll what its task sets, at most
  an hour. The session runs with no parallel query, and the agent uses one connection at a time, for
  one task (for each page of columns, one connection). Run one agent for each source.
- **agent.yaml:** `host`/`port` = the listener; `tls: true` = TCPS, with the server's certificate checked against the
  host, so the agent's runtime must trust its CA; `kind` = `cloud` (RDS) or `onprem`; `username` and its password;
  `options.service_name` = the PDB's service, or a non-CDB's. The user name is unquoted, and the agent writes it in upper
  case, as the server does.
- **The trail's size:** the table has no index on time, so each poll reads the whole day's partition, whatever its
  window, and a poll's cost follows the day's records. No day is too large to read: a busy trail is read less often, down
  to once a day, so its findings arrive later, failed sign-ins among them. A poll time you set yourself always wins. A
  read too large for one upload goes in parts. Keep the trail in a tablespace of its own, not one it shares with your
  data, with daily partitions, as the setup script does: when `SYSAUX` fills, Oracle sends every record to spillover files
  with no error, and every audited statement slows sharply.
- **Amazon RDS:** RDS's default parameter group sets `audit_trail = NONE`, and with that unified auditing writes
  nothing at all: give the instance a parameter group of your own with `audit_trail` set to `DB` (a default group cannot be
  changed or copied, so create one in the same family; copy a group of your own), attach it and reboot once. The setup
  script places the trail before that reboot, because a new location applies only to partitions made after it.
- **The probe's checks:** `container`, `platform`, `poll_view`, `audit_trail` (the session has an audit session ID),
  `views`, `partition`, `room`, `spillover`, `failed_signins`, `default_policies`, `level`, `profile`, `resource_limit`,
  `source_column`, `old_audit_settings`, `purge_job` and `password_expiry`, each `ok`, `warn` or `fail` with what to
  change. A `fail` refuses the source: the agent runs no poll on it, and probes it again every 5 minutes. Only a source
  that could never return a record fails. How the trail is purged, by a job or up to a time, is reported, and is your call.
- **A refused sign-in** (wrong password, an expired password, no `CREATE SESSION`): the agent stops signing in to that
  source, for its probe and its tasks, until it restarts, so it never locks the user or fills your trail with its own
  failed sign-ins. Fix it, then restart the agent. **A locked account** is held the same way for an hour, then tried once,
  which is one failed sign-in in your trail an hour: a lock can end without the agent, and once the account is
  open the agent goes on with no restart.
- **The driver** is Oracle's ODP.NET Core, under Oracle's own licence, which is in the image at
  `/app/licenses/LICENSE.txt`, with its third-party notices in `/app/licenses/info.txt`.

## Security

- Minimal image (`mcr.microsoft.com/dotnet/runtime:10.0-noble-chiseled`): no shell, no package manager.
- Runs as UID 10001, read-only root filesystem, all capabilities dropped, `no-new-privileges`.
- Listens on nothing. Outbound HTTPS to Trailox and connections to your databases only; proxy and
  private-CA aware through the standard environment variables.
- Images are signed with Sigstore cosign and carry SPDX and CycloneDX SBOM attestations. The
  multi-platform index a tag points to is signed, and so is each platform's image; each platform's
  image carries its own SBOMs, and the index carries both:

      cosign verify ghcr.io/trailox-security/trailox-agent:1 \
        --certificate-identity-regexp '^https://github.com/Trailox-Security/trailox-agent/' \
        --certificate-oidc-issuer https://token.actions.githubusercontent.com

- The agent key is a bearer credential. Rotate or revoke it from the Agents page; a revoked key
  stops working on the agent's next request.

## Building

    dotnet test
    docker build -t trailox-agent:dev .
    docker buildx build --platform linux/arm64 -t trailox-agent:dev-arm64 .   # another platform

## Protocol

[`docs/PROTOCOL.md`](docs/PROTOCOL.md): the requests the agent sends and the SQL it runs.

## License

Apache-2.0. See [LICENSE](LICENSE).
