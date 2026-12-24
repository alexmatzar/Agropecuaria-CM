-- Identidad externa (emisor, sujeto) -> principal interno. "uid" en las tablas anteriores es el principal:
-- conserva los valores históricos y deja de depender de un proveedor.
CREATE TABLE cloud_identities (
    issuer TEXT NOT NULL CHECK(issuer<>''), subject TEXT NOT NULL CHECK(subject<>''), principal TEXT NOT NULL CHECK(principal<>''),
    linked_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY(issuer,subject), UNIQUE(issuer,principal));
CREATE INDEX ix_cloud_memberships_uid ON cloud_memberships(uid);
CREATE INDEX ix_cloud_device_audit_scope ON cloud_device_audit(tenant_id,store_id,id DESC);

-- Contexto por transacción (set_config(..., true)). Si falta o quedó vacío tras un commit, NULLIF devuelve NULL y nada coincide.
DO $$
DECLARE
    item TEXT;
    scope CONSTANT TEXT := 'tenant_id=(SELECT NULLIF(current_setting(''app.tenant_id'',true),'''')) AND store_id=(SELECT NULLIF(current_setting(''app.store_id'',true),''''))';
BEGIN
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO pos_app', current_schema());
    FOR item IN SELECT table_name FROM information_schema.columns
        WHERE table_schema=current_schema() AND column_name='tenant_id' ORDER BY table_name
    LOOP
        EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', item);
        EXECUTE format('CREATE POLICY store_scope ON %I TO pos_app USING (%s) WITH CHECK (%s)', item, scope, scope);
    END LOOP;
END $$;

-- Antes de conocer la tienda: una persona autenticada solo descubre sus propias membresías
-- y un dispositivo sin verificar solo puede leer su propia fila.
CREATE POLICY own_memberships ON cloud_memberships FOR SELECT TO pos_app
    USING (uid=(SELECT NULLIF(current_setting('app.principal_id',true),'')));
CREATE POLICY own_device ON cloud_devices FOR SELECT TO pos_app
    USING (tenant_id||'/'||store_id||'/'||device_id::text=(SELECT NULLIF(current_setting('app.device_key',true),'')));

ALTER TABLE cloud_identities ENABLE ROW LEVEL SECURITY;
CREATE POLICY own_identity ON cloud_identities FOR SELECT TO pos_app
    USING (issuer=(SELECT NULLIF(current_setting('app.issuer',true),'')) AND subject=(SELECT NULLIF(current_setting('app.subject',true),'')));
-- La subconsulta también pasa por RLS: solo identidades de miembros de la tienda activa.
CREATE POLICY store_identities ON cloud_identities FOR SELECT TO pos_app
    USING (EXISTS (SELECT 1 FROM cloud_memberships m WHERE m.uid=principal
        AND m.tenant_id=(SELECT NULLIF(current_setting('app.tenant_id',true),'')) AND m.store_id=(SELECT NULLIF(current_setting('app.store_id',true),''))));
-- Solo se vincula un principal que el diario de esta tienda reservó.
CREATE POLICY reserved_identity ON cloud_identities FOR INSERT TO pos_app
    WITH CHECK (EXISTS (SELECT 1 FROM cloud_user_provisioning p WHERE p.target_uid=principal AND p.state='Pending'));

ALTER TABLE cloud_schema_migrations ENABLE ROW LEVEL SECURITY;
CREATE POLICY schema_version ON cloud_schema_migrations FOR SELECT TO pos_app USING (true);

-- Privilegio mínimo: eventos, ventas, caja y auditoría solo se agregan. No hay DELETE salvo la referencia vigente a una foto.
GRANT SELECT ON cloud_schema_migrations TO pos_app;
GRANT SELECT, INSERT ON cloud_identities, cloud_events, cloud_prices, cloud_sales, cloud_sale_lines, cloud_inventory_movements,
    cloud_inventory_documents, cloud_legacy_records, cloud_cash_entries, cloud_sale_adjustments, cloud_device_audit, cloud_account_audit TO pos_app;
GRANT SELECT, UPDATE (store_id) ON cloud_stores TO pos_app; -- UPDATE solo habilita SELECT ... FOR UPDATE como bloqueo de tienda.
GRANT SELECT, INSERT, UPDATE (role,active,must_change,max_discount_bps,version) ON cloud_memberships TO pos_app;
GRANT SELECT, INSERT, UPDATE (state,result_json,completed_at) ON cloud_user_provisioning TO pos_app;
GRANT SELECT, INSERT, UPDATE (head_cursor) ON cloud_replication TO pos_app;
GRANT SELECT, INSERT, UPDATE (active,last_sequence,legacy_sales) ON cloud_devices TO pos_app;
GRANT SELECT, INSERT, UPDATE (stock_base) ON cloud_products TO pos_app;
GRANT SELECT, INSERT, UPDATE (revision,closed) ON cloud_cash_shifts TO pos_app;
GRANT SELECT, INSERT, UPDATE (hash,event_id), DELETE ON cloud_product_images TO pos_app;
