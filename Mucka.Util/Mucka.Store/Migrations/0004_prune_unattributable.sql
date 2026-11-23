-- The index on npc_stamina_reads(persona_session_id), which not every path through 0003 created.
-- IF NOT EXISTS, so a file that got it from 0003 is unaffected.
--
-- This script deletes nothing. The file name is its key in SchemaVersions and stays.
CREATE INDEX IF NOT EXISTS ix_stamina_reads_session ON npc_stamina_reads(persona_session_id);
