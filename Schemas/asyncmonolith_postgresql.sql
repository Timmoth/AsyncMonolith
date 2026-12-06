START TRANSACTION;

CREATE TABLE consumer_messages (
    id text NOT NULL,
    created_at bigint NOT NULL,
    available_after bigint NOT NULL,
    attempts integer NOT NULL,
    consumer_type text NOT NULL,
    payload_type text NOT NULL,
    payload text NOT NULL,
    insert_id text NOT NULL,
    trace_id text NULL,
    span_id text NULL,
    rail_id integer NOT NULL DEFAULT 0,
    last_error text NULL,

    CONSTRAINT "PK_consumer_messages" PRIMARY KEY (id)
);

CREATE TABLE poisoned_messages (
    id text NOT NULL,
    created_at bigint NOT NULL,
    available_after bigint NOT NULL,
    attempts integer NOT NULL,
    consumer_type text NOT NULL,
    payload_type text NOT NULL,
    payload text NOT NULL,
    insert_id text NOT NULL,
    trace_id text NULL,
    span_id text NULL,
    rail_id integer NOT NULL DEFAULT 0,
    last_error text NULL,
    
    CONSTRAINT "PK_poisoned_messages" PRIMARY KEY (id)
);

CREATE TABLE scheduled_messages (
    id text NOT NULL,
    tag text,
    available_after bigint NOT NULL,
    chron_expression text NOT NULL,
    chron_timezone text NOT NULL,
    payload_type text NOT NULL,
    payload text NOT NULL,
    CONSTRAINT "PK_scheduled_messages" PRIMARY KEY (id)
);

CREATE UNIQUE INDEX "IX_consumer_messages_insert_id_consumer_type" ON consumer_messages (insert_id, consumer_type);
CREATE INDEX "IX_consumer_messages_rail_id_available_after" ON consumer_messages (rail_id, available_after);
CREATE INDEX "IX_poisoned_messages_created_at" ON poisoned_messages (created_at);
CREATE INDEX "IX_scheduled_messages_available_after" ON scheduled_messages (available_after);
CREATE INDEX "IX_scheduled_messages_tag" ON scheduled_messages (tag);

COMMIT;

