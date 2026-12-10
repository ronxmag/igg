-- Editor roles (the admin, console er1 "yes", 8 Dec 2026): gm | controller. editor_admin stays the login gate.
-- Every account that already has editor access becomes a controller (today: only the admin). Idempotent.
BEGIN;
ALTER TABLE public.accounts ADD COLUMN IF NOT EXISTS editor_role text;
ALTER TABLE public.accounts DROP CONSTRAINT IF EXISTS accounts_editor_role_check;
ALTER TABLE public.accounts ADD CONSTRAINT accounts_editor_role_check CHECK (editor_role IS NULL OR editor_role IN ('gm', 'controller'));
UPDATE public.accounts SET editor_role = 'controller' WHERE editor_admin AND editor_role IS NULL;
COMMENT ON COLUMN public.accounts.editor_role IS 'Editor role: gm | controller (NULL = controller). Editor only; character GM powers are separate.';
COMMIT;
