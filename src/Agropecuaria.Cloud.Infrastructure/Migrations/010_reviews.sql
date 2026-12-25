-- Operaciones recibidas que todavía no pueden entrar en los libros (ADR 006). Se conserva el original; no hay DELETE.
CREATE TABLE cloud_reviews (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, event_id UUID NOT NULL,
    number BIGINT GENERATED ALWAYS AS IDENTITY,
    source_device_id UUID NOT NULL, device_id UUID NOT NULL, sequence BIGINT NOT NULL CHECK(sequence>0),
    kind TEXT NOT NULL, operator_id UUID, envelope_json TEXT NOT NULL,
    content_hash BYTEA NOT NULL CHECK(octet_length(content_hash)=32), received_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    state TEXT NOT NULL CHECK(state IN ('Waiting','RequiresReview','Decided','Blocked','Accepted','Regularized','Contested','Compensated','Closed')),
    code TEXT, decision TEXT CHECK(decision IN ('Regularize','Contest')), steps INTEGER NOT NULL DEFAULT 0 CHECK(steps>=0),
    PRIMARY KEY(tenant_id,store_id,event_id),
    -- Una decisión solo puede terminar en su propio resultado, y ese resultado exige la decisión.
    CHECK(state<>'Accepted' OR decision IS NULL), CHECK(state<>'Regularized' OR COALESCE(decision,'')='Regularize'),
    CHECK(state<>'Contested' OR COALESCE(decision,'')='Contest'), CHECK(state<>'Decided' OR decision IS NOT NULL),
    FOREIGN KEY(tenant_id,store_id,device_id) REFERENCES cloud_devices(tenant_id,store_id,device_id),
    FOREIGN KEY(tenant_id,store_id,source_device_id) REFERENCES cloud_devices(tenant_id,store_id,device_id));
CREATE UNIQUE INDEX ux_cloud_review_queue ON cloud_reviews(tenant_id,store_id,device_id,sequence);
CREATE UNIQUE INDEX ux_cloud_review_number ON cloud_reviews(tenant_id,store_id,number);
CREATE INDEX ix_cloud_review_open ON cloud_reviews(tenant_id,store_id,device_id,sequence) WHERE state IN ('Waiting','RequiresReview','Decided','Blocked');

-- Historial financiero: cada paso se agrega con hora del servidor. actor_id vacío significa el propio protocolo.
CREATE TABLE cloud_review_steps (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, event_id UUID NOT NULL, step INTEGER NOT NULL CHECK(step>0),
    action TEXT NOT NULL CHECK(action<>''), actor_id UUID, actor_uid TEXT, code TEXT, reason TEXT,
    operation_id UUID, request_hash BYTEA CHECK(octet_length(request_hash)=32), reference_event_id UUID,
    at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY(tenant_id,store_id,event_id,step),
    CHECK((actor_id IS NULL)=(actor_uid IS NULL)), CHECK((actor_id IS NULL)=(operation_id IS NULL)),
    CHECK((operation_id IS NULL)=(request_hash IS NULL)), CHECK(actor_id IS NULL OR reason IS NOT NULL),
    FOREIGN KEY(tenant_id,store_id,event_id) REFERENCES cloud_reviews(tenant_id,store_id,event_id),
    -- La referencia de una compensación es una operación que ya está en los libros.
    FOREIGN KEY(tenant_id,store_id,reference_event_id) REFERENCES cloud_events(tenant_id,store_id,event_id));
CREATE UNIQUE INDEX ux_cloud_review_operation ON cloud_review_steps(tenant_id,store_id,operation_id,event_id) WHERE operation_id IS NOT NULL;
CREATE UNIQUE INDEX ux_cloud_review_reference ON cloud_review_steps(tenant_id,store_id,reference_event_id) WHERE reference_event_id IS NOT NULL;

DO $$
DECLARE
    item TEXT;
    scope CONSTANT TEXT := 'tenant_id=(SELECT NULLIF(current_setting(''app.tenant_id'',true),'''')) AND store_id=(SELECT NULLIF(current_setting(''app.store_id'',true),''''))';
BEGIN
    FOREACH item IN ARRAY ARRAY['cloud_reviews','cloud_review_steps'] LOOP
        EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY', item);
        EXECUTE format('CREATE POLICY store_scope ON %I TO pos_app USING (%s) WITH CHECK (%s)', item, scope, scope);
    END LOOP;
END $$;
-- El operador, el contenido y el equipo de origen no se pueden cambiar. device_id y sequence cambian solo al recuperar el equipo.
GRANT SELECT, INSERT, UPDATE (device_id,sequence,state,code,decision,steps) ON cloud_reviews TO pos_app;
GRANT SELECT, INSERT ON cloud_review_steps TO pos_app;
