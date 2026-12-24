-- Contraseña local aleatoria para los servicios de Supabase. Solo se ejecuta al crear el volumen.
\getenv pgpass POSTGRES_PASSWORD
ALTER USER authenticator WITH PASSWORD :'pgpass';
ALTER USER supabase_auth_admin WITH PASSWORD :'pgpass';
ALTER USER supabase_storage_admin WITH PASSWORD :'pgpass';
