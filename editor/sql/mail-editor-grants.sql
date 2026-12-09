-- MAIL-PARCEL step B: the rights the editor's database role needs for the Mail page (GM letters).
--
-- Server migration 20261205_262_mail_letters grants these to gweditor when that role exists. This file is the fallback
-- for an editor role created later (or under another name). Without the grants the Mail page says the editor may not
-- read (or change) letters instead of working.
--
-- Run as the postgres superuser inside the game database AFTER the server release that applies migration 262 (safe to
-- run again; a table that does not exist yet is skipped):
--   sudo -u postgres psql -d godswar -v editor_role=gweditor -f mail-editor-grants.sql
-- Remove with the matching REVOKEs. A GM delete is an UPDATE (deleted_at, deleted_by); DELETE is only needed for Undo of
-- a sent GM letter, which removes that one row. mail_blocks is read only.
\set ON_ERROR_STOP on
\set QUIET on

SELECT format('GRANT SELECT, INSERT, UPDATE, DELETE ON public.%I TO %I', 'mail_letters', :'editor_role')
WHERE to_regclass('public.mail_letters') IS NOT NULL \gexec
SELECT format('GRANT SELECT ON public.%I TO %I', 'mail_blocks', :'editor_role')
WHERE to_regclass('public.mail_blocks') IS NOT NULL \gexec
