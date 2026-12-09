-- Undo of launcher-status.sql (the site then answers /api/launcher/status with 503 and launchers hide the button).
DROP VIEW IF EXISTS signup.public_launcher_status;
