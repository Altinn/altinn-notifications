-- =============================================================================
-- Utsett, pause eller kanseller fremtidige varslingsordrer for én avsender + ressurs
-- =============================================================================
--
-- Hva skriptet rører:
--   Bare ordrer med processedstatus = 'Registered', dvs. ordrer som ennå ikke er
--   plukket opp av getorders_pastsendtime_updatestatus() (den tar ordrer med
--   requestedsendtime <= now() + 1 minutt og setter dem til 'Processing').
--   Ordrer som allerede er 'Processing'/'Processed'/'Completed' har fått rader i
--   emailnotifications/smsnotifications og stoppes IKKE av dette skriptet.
--   Påminnelser (type = 'Reminder') er egne ordre-rader med samme ResourceId og
--   blir derfor med.
--
-- Hvorfor JSON-en også oppdateres ved utsettelse:
--   Prosesseringen leser ordren fra notificationorder (jsonb), og utløpstiden for
--   e-post/SMS beregnes fra RequestedSendTime i JSON-en (+48 timer, eller
--   dagtidsregelen). Flyttes bare kolonnen, blir varslene laget med en utløpstid
--   som kan ha passert, og de feiler med Failed_TTL. Derfor oppdateres begge.
--
-- Sporbarhet:
--   Hver endret ordre får en rad i ops.order_interventions med hvem (current_user),
--   når, sak/ticket, begrunnelse og verdiene før og etter. Kansellerte ordrer får
--   processedstatus = 'Cancelled', som avsender ser som Order_Cancelled i status-API-et,
--   akkurat som når de kansellerer selv. Alt kan reverseres fra loggen (seksjon 5).
--
-- Bruk: kjør hele skriptet seksjon for seksjon i én sesjon. Seksjon 3 og 4 kjøres
-- i en transaksjon: se på resultatet, og avslutt med COMMIT eller ROLLBACK.
-- =============================================================================


-- -----------------------------------------------------------------------------
-- 0. Engangsoppsett: loggtabell
-- -----------------------------------------------------------------------------
CREATE SCHEMA IF NOT EXISTS ops;

CREATE TABLE IF NOT EXISTS ops.order_interventions (
    _id                   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    performed             timestamptz NOT NULL DEFAULT now(),
    performedby           text        NOT NULL DEFAULT current_user,
    ticket                text        NOT NULL,
    reason                text        NOT NULL,
    action                text        NOT NULL CHECK (action IN ('Postponed', 'Cancelled', 'Resumed', 'Uncancelled')),
    orderid               bigint      NOT NULL,   -- notifications.orders._id (ingen FK, så opprydding av ordrer ikke blokkeres)
    alternateid           uuid        NOT NULL,
    creatorname           text        NOT NULL,
    ordertype             text        NOT NULL,
    resourceid            text,
    old_requestedsendtime timestamptz NOT NULL,
    new_requestedsendtime timestamptz NOT NULL,
    old_processedstatus   text        NOT NULL,
    new_processedstatus   text        NOT NULL
);

CREATE INDEX IF NOT EXISTS order_interventions_ticket ON ops.order_interventions (ticket, action);


-- -----------------------------------------------------------------------------
-- 1. Parametre (fyll inn)
-- -----------------------------------------------------------------------------
DROP TABLE IF EXISTS pg_temp.params;
CREATE TEMP TABLE params AS
SELECT
    'ttd'::text                               AS creator,        -- notifications.orders.creatorname
    'urn:altinn:resource:min-ressurs'::text   AS resource,       -- med eller uten urn:altinn:resource:-prefiks
    NULL::timestamptz                         AS sendtime_from,  -- valgfritt: bare ordrer med requestedsendtime >= denne
    NULL::timestamptz                         AS sendtime_to,    -- valgfritt: bare ordrer med requestedsendtime <  denne
    'INC-0000'::text                          AS ticket,         -- sak/hendelse, brukes også for å reversere
    'Begrunnelse her'::text                   AS reason,
    -- Utsettelse: enten flytt alle med et intervall (beholder avstanden til påminnelser) ...
    interval '2 days'                         AS shift,
    -- ... eller sett et fast nytt tidspunkt (overstyrer shift). Pause = langt frem, f.eks. '2100-01-01'.
    NULL::timestamptz                         AS new_sendtime;


-- -----------------------------------------------------------------------------
-- 2. Forhåndsvisning (endrer ingenting)
-- -----------------------------------------------------------------------------
-- 2a. Ordrer som treffes, fordelt på type og status. Bare 'Registered' kan endres.
--     Begrenset til ordrer med sendetid de siste 7 dagene og fremover, så spørringen
--     kan bruke indeksen på requestedsendtime.
SELECT o.type,
       o.processedstatus,
       count(*)                 AS orders,
       min(o.requestedsendtime) AS first_sendtime,
       max(o.requestedsendtime) AS last_sendtime
FROM notifications.orders o
CROSS JOIN params p
WHERE o.creatorname = p.creator
  AND o.requestedsendtime >= now() - interval '7 days'
  AND regexp_replace(o.notificationorder->>'ResourceId', '^urn:altinn:resource:', '')
      = regexp_replace(p.resource, '^urn:altinn:resource:', '')
  AND (p.sendtime_from IS NULL OR o.requestedsendtime >= p.sendtime_from)
  AND (p.sendtime_to   IS NULL OR o.requestedsendtime <  p.sendtime_to)
GROUP BY o.type, o.processedstatus
ORDER BY o.type, o.processedstatus;

-- 2b. Varsler som allerede er laget men ikke sendt (result = 'New'). Disse stoppes ikke av skriptet.
SELECT 'email' AS channel, count(*) AS not_sent
FROM notifications.emailnotifications n
JOIN notifications.orders o ON o._id = n._orderid
CROSS JOIN params p
WHERE n.result = 'New'
  AND o.creatorname = p.creator
  AND o.requestedsendtime >= now() - interval '7 days'
  AND regexp_replace(o.notificationorder->>'ResourceId', '^urn:altinn:resource:', '')
      = regexp_replace(p.resource, '^urn:altinn:resource:', '')
UNION ALL
SELECT 'sms', count(*)
FROM notifications.smsnotifications n
JOIN notifications.orders o ON o._id = n._orderid
CROSS JOIN params p
WHERE n.result = 'New'
  AND o.creatorname = p.creator
  AND o.requestedsendtime >= now() - interval '7 days'
  AND regexp_replace(o.notificationorder->>'ResourceId', '^urn:altinn:resource:', '')
      = regexp_replace(p.resource, '^urn:altinn:resource:', '');


-- -----------------------------------------------------------------------------
-- 3A. UTSETT (eller pause): flytt requestedsendtime, i kolonnen og i JSON-en
-- -----------------------------------------------------------------------------
BEGIN;

WITH target AS (
    SELECT o._id, o.alternateid, o.creatorname, o.type, o.requestedsendtime, o.processedstatus,
           o.notificationorder->>'ResourceId' AS resourceid,
           coalesce(p.new_sendtime, o.requestedsendtime + p.shift) AS new_sendtime
    FROM notifications.orders o
    CROSS JOIN params p
    WHERE o.processedstatus = 'Registered'
      AND o.creatorname = p.creator
      AND regexp_replace(o.notificationorder->>'ResourceId', '^urn:altinn:resource:', '')
          = regexp_replace(p.resource, '^urn:altinn:resource:', '')
      AND (p.sendtime_from IS NULL OR o.requestedsendtime >= p.sendtime_from)
      AND (p.sendtime_to   IS NULL OR o.requestedsendtime <  p.sendtime_to)
    FOR UPDATE OF o
),
updated AS (
    UPDATE notifications.orders o
    SET requestedsendtime = t.new_sendtime,
        notificationorder = jsonb_set(o.notificationorder, '{RequestedSendTime}',
            to_jsonb(to_char(t.new_sendtime AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))
    FROM target t
    WHERE o._id = t._id
      AND o.processedstatus = 'Registered'
    RETURNING t.*
)
INSERT INTO ops.order_interventions
    (ticket, reason, action, orderid, alternateid, creatorname, ordertype, resourceid,
     old_requestedsendtime, new_requestedsendtime, old_processedstatus, new_processedstatus)
SELECT p.ticket, p.reason, 'Postponed', u._id, u.alternateid, u.creatorname, u.type::text, u.resourceid,
       u.requestedsendtime, u.new_sendtime, u.processedstatus::text, 'Registered'
FROM updated u
CROSS JOIN params p
RETURNING orderid, alternateid, ordertype, old_requestedsendtime, new_requestedsendtime;

-- Se over antallet og tidene over, og avslutt med én av disse:
-- COMMIT;
-- ROLLBACK;


-- -----------------------------------------------------------------------------
-- 3B. KANSELLER: sett processedstatus = 'Cancelled' (samme som cancel-API-et gjør)
-- -----------------------------------------------------------------------------
BEGIN;

WITH target AS (
    SELECT o._id, o.alternateid, o.creatorname, o.type, o.requestedsendtime, o.processedstatus,
           o.notificationorder->>'ResourceId' AS resourceid
    FROM notifications.orders o
    CROSS JOIN params p
    WHERE o.processedstatus = 'Registered'
      AND o.creatorname = p.creator
      AND regexp_replace(o.notificationorder->>'ResourceId', '^urn:altinn:resource:', '')
          = regexp_replace(p.resource, '^urn:altinn:resource:', '')
      AND (p.sendtime_from IS NULL OR o.requestedsendtime >= p.sendtime_from)
      AND (p.sendtime_to   IS NULL OR o.requestedsendtime <  p.sendtime_to)
    FOR UPDATE OF o
),
updated AS (
    UPDATE notifications.orders o
    SET processedstatus = 'Cancelled',
        processed = now()
    FROM target t
    WHERE o._id = t._id
      AND o.processedstatus = 'Registered'
    RETURNING t.*
)
INSERT INTO ops.order_interventions
    (ticket, reason, action, orderid, alternateid, creatorname, ordertype, resourceid,
     old_requestedsendtime, new_requestedsendtime, old_processedstatus, new_processedstatus)
SELECT p.ticket, p.reason, 'Cancelled', u._id, u.alternateid, u.creatorname, u.type::text, u.resourceid,
       u.requestedsendtime, u.requestedsendtime, u.processedstatus::text, 'Cancelled'
FROM updated u
CROSS JOIN params p
RETURNING orderid, alternateid, ordertype, old_requestedsendtime, new_processedstatus;

-- COMMIT;
-- ROLLBACK;


-- -----------------------------------------------------------------------------
-- 4. Hva har skjedd? (loggen)
-- -----------------------------------------------------------------------------
SELECT ticket, action, performedby, min(performed) AS performed, count(*) AS orders,
       min(old_requestedsendtime) AS old_first, min(new_requestedsendtime) AS new_first
FROM ops.order_interventions
GROUP BY ticket, action, performedby
ORDER BY min(performed) DESC;

-- Status nå for ordrene i én sak:
SELECT i.action, o.type, o.processedstatus, count(*)
FROM ops.order_interventions i
JOIN notifications.orders o ON o._id = i.orderid
WHERE i.ticket = (SELECT ticket FROM params)
GROUP BY i.action, o.type, o.processedstatus;


-- -----------------------------------------------------------------------------
-- 5. REVERSER (fra loggen, for saken i params.ticket)
-- -----------------------------------------------------------------------------
-- 5A. Gjenoppta utsatte/pausede ordrer: tilbake til opprinnelig sendetid.
--     Er den passert, sendes de nå (neste trigger-kjøring). Ordre som er
--     plukket opp eller endret siden, røres ikke.
BEGIN;

WITH target AS (
    SELECT o._id, o.alternateid, o.creatorname, o.type, o.requestedsendtime, o.processedstatus,
           o.notificationorder->>'ResourceId' AS resourceid,
           greatest(i.old_requestedsendtime, now()) AS new_sendtime
    FROM ops.order_interventions i
    JOIN notifications.orders o ON o._id = i.orderid
    CROSS JOIN params p
    WHERE i.ticket = p.ticket
      AND i.action = 'Postponed'
      AND o.processedstatus = 'Registered'
      AND o.requestedsendtime = i.new_requestedsendtime
      AND NOT EXISTS (SELECT 1 FROM ops.order_interventions later
                      WHERE later.orderid = i.orderid AND later._id > i._id)
    FOR UPDATE OF o
),
updated AS (
    UPDATE notifications.orders o
    SET requestedsendtime = t.new_sendtime,
        notificationorder = jsonb_set(o.notificationorder, '{RequestedSendTime}',
            to_jsonb(to_char(t.new_sendtime AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))
    FROM target t
    WHERE o._id = t._id
      AND o.processedstatus = 'Registered'
    RETURNING t.*
)
INSERT INTO ops.order_interventions
    (ticket, reason, action, orderid, alternateid, creatorname, ordertype, resourceid,
     old_requestedsendtime, new_requestedsendtime, old_processedstatus, new_processedstatus)
SELECT p.ticket, p.reason, 'Resumed', u._id, u.alternateid, u.creatorname, u.type::text, u.resourceid,
       u.requestedsendtime, u.new_sendtime, u.processedstatus::text, 'Registered'
FROM updated u
CROSS JOIN params p
RETURNING orderid, alternateid, ordertype, old_requestedsendtime, new_requestedsendtime;

-- COMMIT;
-- ROLLBACK;

-- 5B. Angre kansellering: tilbake til 'Registered'. Er sendetiden passert, settes den
--     til nå (i kolonnen og JSON-en), så varslene sendes ved neste trigger-kjøring og
--     ikke lages med en utløpstid som allerede er passert.
BEGIN;

WITH target AS (
    SELECT o._id, o.alternateid, o.creatorname, o.type, o.requestedsendtime, o.processedstatus,
           o.notificationorder->>'ResourceId' AS resourceid,
           greatest(o.requestedsendtime, now()) AS new_sendtime
    FROM ops.order_interventions i
    JOIN notifications.orders o ON o._id = i.orderid
    CROSS JOIN params p
    WHERE i.ticket = p.ticket
      AND i.action = 'Cancelled'
      AND o.processedstatus = 'Cancelled'
      AND NOT EXISTS (SELECT 1 FROM ops.order_interventions later
                      WHERE later.orderid = i.orderid AND later._id > i._id)
    FOR UPDATE OF o
),
updated AS (
    UPDATE notifications.orders o
    SET processedstatus = 'Registered',
        processed = now(),
        requestedsendtime = t.new_sendtime,
        notificationorder = jsonb_set(o.notificationorder, '{RequestedSendTime}',
            to_jsonb(to_char(t.new_sendtime AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')))
    FROM target t
    WHERE o._id = t._id
      AND o.processedstatus = 'Cancelled'
    RETURNING t.*
)
INSERT INTO ops.order_interventions
    (ticket, reason, action, orderid, alternateid, creatorname, ordertype, resourceid,
     old_requestedsendtime, new_requestedsendtime, old_processedstatus, new_processedstatus)
SELECT p.ticket, p.reason, 'Uncancelled', u._id, u.alternateid, u.creatorname, u.type::text, u.resourceid,
       u.requestedsendtime, u.new_sendtime, u.processedstatus::text, 'Registered'
FROM updated u
CROSS JOIN params p
RETURNING orderid, alternateid, ordertype, old_requestedsendtime, new_requestedsendtime;

-- COMMIT;
-- ROLLBACK;
