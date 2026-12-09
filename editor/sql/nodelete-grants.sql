-- NODELETE (the admin 26 Nov: "online editor should keep old character and not auto delete but allow manual delete"): rights
-- for Character > Account > deleted character > "Delete permanently" and its Restore (modules/character.py
-- character_full_delete / _char_full_restore), on top of w23-account-delete-grants.sql (run that one first: SELECT,
-- INSERT, DELETE on the character's tables and SET ON PARAMETER session_replication_role).
--
-- A permanent delete of ONE character keeps the rows of tables whose foreign key to the character (or its pets) is
-- ON DELETE SET NULL and only clears that link, as the database would (a per-account login award stays claimed for the
-- account; pet audit and marriage history stay). Restore puts the link back. That needs UPDATE on exactly those
-- columns, found at run time from pg_constraint (today: login_window_award_claims.character_id,
-- pet_operation_audit.user_id / pet_id, character_marriages.groom_id / bride_id).
--
-- Tables and columns are found when the file runs; the server creates character_marriages and operator_log on first use,
-- so RUN IT AGAIN after a server release that adds such a table or key (like w23-account-delete-grants.sql).
-- Run as the postgres superuser inside the game database (no restart; the editor's plan checks these rights):
--   sudo -u postgres psql -d godswar -v ON_ERROR_STOP=1 -v editor_role=gweditor -f nodelete-grants.sql
-- Remove with: REVOKE UPDATE (<column>) ON <table> FROM gweditor; for the columns listed above, and
-- REVOKE UPDATE (status, ended_at, end_kind, ended_by, end_fine_reputation, end_fine_silver) ON public.character_marriages FROM gweditor;
-- REVOKE INSERT ON public.operator_log FROM gweditor; (live already had that one on 26 Nov)
\set ON_ERROR_STOP on
\set QUIET on

SELECT format('GRANT UPDATE (%I) ON %I.%I TO %I', a.attname, cn.nspname, cl.relname, :'editor_role')
FROM pg_constraint k
JOIN pg_class cl ON cl.oid = k.conrelid JOIN pg_namespace cn ON cn.oid = cl.relnamespace
JOIN pg_class pl ON pl.oid = k.confrelid JOIN pg_namespace pn ON pn.oid = pl.relnamespace
JOIN pg_attribute a ON a.attrelid = k.conrelid AND a.attnum = ANY (k.conkey)
WHERE k.contype = 'f' AND k.confdeltype = 'n' AND pn.nspname = 'public'
  AND pl.relname IN ('character_base', 'character_pets') AND cn.nspname = 'public'
ORDER BY 1 \gexec

-- The game-style character delete (editor Delete / Swap in / Retire, _tombstone_sql) fires the trigger
-- character_marriages_end_on_tombstone, which UPDATEs public.character_marriages (status, ended_at, end_kind, ended_by,
-- fines) as the calling user. PostgreSQL checks that right even when the character is not married, so without it
-- every editor tombstone fails with "permission denied for table character_marriages" (found 26 Nov: live gweditor
-- has SELECT only). Restoring the second character needs a Swap, i.e. a tombstone of the active character.
-- Only the columns that trigger sets (the link columns groom_id / bride_id are granted above). When the character is
-- engaged or married the same trigger also deletes the couple's marriage titles (character_title_grants: DELETE is in
-- w23-account-delete-grants.sql) and writes an operator_log line, so INSERT on operator_log is granted too.
SELECT format('GRANT UPDATE (status, ended_at, end_kind, ended_by, end_fine_reputation, end_fine_silver) ON public.character_marriages TO %I',
              :'editor_role')
WHERE to_regclass('public.character_marriages') IS NOT NULL \gexec
SELECT format('GRANT INSERT ON public.operator_log TO %I', :'editor_role')
WHERE to_regclass('public.operator_log') IS NOT NULL \gexec

\echo NODELETE grants applied
