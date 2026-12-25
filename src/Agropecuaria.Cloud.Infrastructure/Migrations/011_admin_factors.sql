-- Autenticador de cada administrador confirmado con un código enviado a su correo (ADR 003).
-- Solo se guarda el identificador del factor en el proveedor; el secreto TOTP nunca llega aquí.
-- Los administradores anteriores confirman una vez en su siguiente entrada: no se supone que ya lo hicieron.
CREATE TABLE cloud_admin_factors (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, operator_id TEXT NOT NULL,
    factors TEXT NOT NULL CHECK(factors<>''), confirmed_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY(tenant_id,store_id,operator_id),
    FOREIGN KEY(tenant_id,store_id) REFERENCES cloud_stores(tenant_id,store_id));
ALTER TABLE cloud_admin_factors ENABLE ROW LEVEL SECURITY;
CREATE POLICY store_scope ON cloud_admin_factors TO pos_app
    USING (tenant_id=(SELECT NULLIF(current_setting('app.tenant_id',true),'')) AND store_id=(SELECT NULLIF(current_setting('app.store_id',true),'')))
    WITH CHECK (tenant_id=(SELECT NULLIF(current_setting('app.tenant_id',true),'')) AND store_id=(SELECT NULLIF(current_setting('app.store_id',true),'')));
GRANT SELECT, INSERT, UPDATE (factors,confirmed_at) ON cloud_admin_factors TO pos_app;
