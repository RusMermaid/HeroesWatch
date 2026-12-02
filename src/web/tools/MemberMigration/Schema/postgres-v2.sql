-- Canonical logical catalog for the v2 member schema. Run with search_path=pg_catalog.
-- Index and constraint names and object OIDs are deliberately excluded. Public/member rows are never read.
WITH relations AS (
    SELECT c.oid, n.nspname || '.' || c.relname AS relation
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE n.nspname IN ('member_private', 'member_public') AND c.relkind = 'r'
), shape AS (
    SELECT r.relation, jsonb_build_array(
        'column', a.attname, tn.nspname, t.typname, a.atttypmod, a.attnotnull,
        cn.nspname, col.collname, a.attidentity, a.attgenerated,
        pg_get_expr(d.adbin, d.adrelid),
        -- Before PG18, NOT NULL lives only in attnotnull. PG18 also exposes validated/enforced state.
        NOT EXISTS (SELECT 1 FROM pg_constraint nn
                    WHERE nn.conrelid = r.oid AND nn.contype = 'n' AND a.attnum = ANY(nn.conkey)
                      AND (NOT nn.convalidated OR (to_jsonb(nn)->>'conenforced')::boolean IS FALSE))
    ) AS item
    FROM relations r JOIN pg_attribute a ON a.attrelid = r.oid AND a.attnum > 0 AND NOT a.attisdropped
    JOIN pg_type t ON t.oid = a.atttypid JOIN pg_namespace tn ON tn.oid = t.typnamespace
    LEFT JOIN pg_attrdef d ON d.adrelid = r.oid AND d.adnum = a.attnum
    LEFT JOIN pg_collation col ON col.oid = a.attcollation LEFT JOIN pg_namespace cn ON cn.oid = col.collnamespace

    UNION ALL
    SELECT r.relation, jsonb_build_array(
        'constraint', c.contype, pg_get_constraintdef(c.oid, false), c.convalidated,
        COALESCE((to_jsonb(c)->>'conenforced')::boolean, true), c.condeferrable, c.condeferred,
        -- A validated foreign key with disabled or replica-only triggers cannot enforce ordinary writes.
        ARRAY(SELECT tr.tgenabled FROM pg_trigger tr WHERE tr.tgconstraint = c.oid AND tr.tgisinternal
              ORDER BY tr.tgtype, tr.tgenabled)
    )
    FROM relations r JOIN pg_constraint c ON c.conrelid = r.oid
    WHERE c.contype <> 'n'

    UNION ALL
    SELECT r.relation, jsonb_build_array(
        'index', am.amname, i.indisprimary, i.indisunique, i.indimmediate, i.indnullsnotdistinct,
        i.indisvalid, i.indisready, i.indislive, i.indnkeyatts, pg_get_expr(i.indpred, i.indrelid),
        (SELECT jsonb_agg(jsonb_build_array(
                    pg_get_indexdef(i.indexrelid, k.pos + 1, false), onsp.nspname, op.opcname,
                    cn.nspname, col.collname, i.indoption[k.pos]) ORDER BY k.pos)
         FROM generate_series(0, i.indnatts - 1) AS k(pos)
         LEFT JOIN pg_opclass op ON op.oid = i.indclass[k.pos]
         LEFT JOIN pg_namespace onsp ON onsp.oid = op.opcnamespace
         LEFT JOIN pg_collation col ON col.oid = i.indcollation[k.pos]
         LEFT JOIN pg_namespace cn ON cn.oid = col.collnamespace)
    )
    FROM relations r JOIN pg_index i ON i.indrelid = r.oid
    JOIN pg_class idx ON idx.oid = i.indexrelid JOIN pg_am am ON am.oid = idx.relam

    UNION ALL
    SELECT r.relation, jsonb_build_array(
        'identity sequence', a.attname, sn.nspname, s.relname, t.typname, q.seqstart, q.seqincrement,
        q.seqmin, q.seqmax, q.seqcache, q.seqcycle)
    FROM relations r JOIN pg_depend dep ON dep.refclassid = 'pg_class'::regclass
        AND dep.refobjid = r.oid AND dep.classid = 'pg_class'::regclass AND dep.deptype = 'i'
    JOIN pg_attribute a ON a.attrelid = r.oid AND a.attnum = dep.refobjsubid
    JOIN pg_class s ON s.oid = dep.objid AND s.relkind = 'S' JOIN pg_namespace sn ON sn.oid = s.relnamespace
    JOIN pg_sequence q ON q.seqrelid = s.oid JOIN pg_type t ON t.oid = q.seqtypid
)
SELECT relation, encode(sha256(convert_to(string_agg(item::text, chr(10) ORDER BY item::text COLLATE "C"), 'UTF8')), 'hex')
FROM shape GROUP BY relation ORDER BY relation COLLATE "C";
