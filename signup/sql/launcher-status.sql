-- Launcher 1.1.0 (the admin ml8): read-only view of the two multi-login switches for GET /api/launcher/status.
-- Same statements as in signup-db.sql (re-running that file also creates it). Run as postgres in db godswar:
--   psql -v ON_ERROR_STOP=1 -v role=gw_signup -d godswar -f launcher-status.sql      Undo: launcher-status-undo.sql
CREATE OR REPLACE VIEW signup.public_launcher_status WITH (security_barrier = true) AS
  SELECT rate_key::text AS rate_key, value::numeric AS value
  FROM public.server_rates
  WHERE rate_key IN ('account.multi_login', 'account.multi_login_max_sessions');
SELECT format('GRANT SELECT ON signup.public_launcher_status TO %I', :'role') \gexec
