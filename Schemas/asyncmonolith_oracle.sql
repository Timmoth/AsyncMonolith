-- Oracle 19c or later; on 23ai and later processors also claim batches side by side (see docs/warnings.md).
-- The identifiers are quoted and lower case, as EF Core creates them. AsyncMonolith's queries quote them too,
-- so don't create these tables with unquoted names.

CREATE TABLE "consumer_messages" (
    "id" NVARCHAR2(450) NOT NULL,
    "created_at" NUMBER(19) NOT NULL,
    "available_after" NUMBER(19) NOT NULL,
    "attempts" NUMBER(10) NOT NULL,
    "consumer_type" NVARCHAR2(450) NOT NULL,
    "rail_id" NUMBER(10) DEFAULT 0 NOT NULL,
    "payload_type" NVARCHAR2(2000) NOT NULL,
    "payload" NCLOB NOT NULL,
    "insert_id" NVARCHAR2(450) NOT NULL,
    "trace_id" NVARCHAR2(2000) NULL,
    "span_id" NVARCHAR2(2000) NULL,
    "last_error" NCLOB NULL,
    CONSTRAINT "PK_consumer_messages" PRIMARY KEY ("id")
);

CREATE TABLE "poisoned_messages" (
    "id" NVARCHAR2(450) NOT NULL,
    "created_at" NUMBER(19) NOT NULL,
    "available_after" NUMBER(19) NOT NULL,
    "attempts" NUMBER(10) NOT NULL,
    "consumer_type" NVARCHAR2(2000) NOT NULL,
    "rail_id" NUMBER(10) DEFAULT 0 NOT NULL,
    "payload_type" NVARCHAR2(2000) NOT NULL,
    "payload" NCLOB NOT NULL,
    "insert_id" NVARCHAR2(2000) NOT NULL,
    "trace_id" NVARCHAR2(2000) NULL,
    "span_id" NVARCHAR2(2000) NULL,
    "last_error" NCLOB NULL,
    CONSTRAINT "PK_poisoned_messages" PRIMARY KEY ("id")
);

CREATE TABLE "scheduled_messages" (
    "id" NVARCHAR2(450) NOT NULL,
    "tag" NVARCHAR2(450) NULL,
    "available_after" NUMBER(19) NOT NULL,
    "chron_expression" NVARCHAR2(2000) NOT NULL,
    "chron_timezone" NVARCHAR2(2000) NOT NULL,
    "payload_type" NVARCHAR2(2000) NOT NULL,
    "payload" NCLOB NOT NULL,
    CONSTRAINT "PK_scheduled_messages" PRIMARY KEY ("id")
);

CREATE UNIQUE INDEX "IX_consumer_messages_insert_id_consumer_type" ON "consumer_messages" ("insert_id", "consumer_type");
CREATE INDEX "IX_consumer_messages_rail_id_available_after" ON "consumer_messages" ("rail_id", "available_after");
CREATE INDEX "IX_poisoned_messages_created_at" ON "poisoned_messages" ("created_at");
CREATE INDEX "IX_scheduled_messages_available_after" ON "scheduled_messages" ("available_after");
CREATE INDEX "IX_scheduled_messages_tag" ON "scheduled_messages" ("tag");
