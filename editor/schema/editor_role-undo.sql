-- Undo schema/editor_role.sql. The editor reads a missing column as controller, so this is safe while it runs.
BEGIN;
ALTER TABLE public.accounts DROP CONSTRAINT IF EXISTS accounts_editor_role_check;
ALTER TABLE public.accounts DROP COLUMN IF EXISTS editor_role;
COMMIT;
