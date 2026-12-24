-- Identidades de base de datos del POS. Idempotente; lo ejecuta un administrador (rol "postgres" en Supabase).
-- pos_owner: dueño del esquema; solo migraciones y los comandos del operador del servidor. pos_app: API en ejecución, sin DDL, sin propiedad y sujeto a RLS.
-- Variables psql requeridas: owner_password, app_password.
\set ON_ERROR_STOP on
-- Supabase guarda el texto del DDL, contraseñas incluidas, en el log y en pg_stat_statements. Nada de esta sesión debe quedar ahí.
SET log_statement = 'none';
SET log_min_error_statement = 'panic';
SET pg_stat_statements.track_utility = off;
SELECT 'CREATE ROLE pos_owner' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'pos_owner') \gexec
SELECT 'CREATE ROLE pos_app' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'pos_app') \gexec
ALTER ROLE pos_owner LOGIN NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'owner_password';
ALTER ROLE pos_app LOGIN NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'app_password';
ALTER ROLE pos_owner SET search_path = pos;
ALTER ROLE pos_app SET search_path = pos;
ALTER ROLE pos_app SET statement_timeout = '30s';
ALTER ROLE pos_app SET idle_in_transaction_session_timeout = '30s';
GRANT pos_owner TO CURRENT_USER WITH SET TRUE;
CREATE SCHEMA IF NOT EXISTS pos AUTHORIZATION pos_owner;
REVOKE ALL ON SCHEMA pos FROM PUBLIC, anon, authenticated, service_role;
REVOKE CREATE ON SCHEMA public FROM PUBLIC;
-- El valor predeterminado global otorga EXECUTE a PUBLIC en funciones nuevas.
SET ROLE pos_owner;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
RESET ROLE;
