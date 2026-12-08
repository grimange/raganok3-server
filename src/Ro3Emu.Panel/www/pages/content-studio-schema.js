'use strict';

// Field descriptions for the manifest editor. SCE's loader owns acceptance and cross-reference rules.
const studioSchemaRange = Object.freeze({ min: 1, max: 8 });
const studioText = (key, label, options) => ({ key, label, kind: 'text', ...options });
const studioNumber = (key, label, options) => ({ key, label, kind: 'number', ...options });
const studioLookup = (key, label, lookup) => ({
  key, label, lookup, kind: lookup.startsWith('@') ? 'text' : 'number',
});
const studioSelect = (key, label, choices, initial) => ({ key, label, kind: 'select', choices, initial });
const studioObject = (key, label, fields, options) => ({ key, label, kind: 'object', fields, ...options });
const studioList = (key, label, singular, entry, hint) => ({ key, label, singular, kind: 'list', entry, hint });
const studioRows = (key, label, singular, fields, hint, context) =>
  studioList(key, label, singular, studioObject(null, singular, fields, { context }), hint);

const studioInteraction = (key, label) => studioLookup(key, label, 'interaction');
const studioNpc = () => studioLookup('npcId', 'Authored NPC', '@npcs');
const studioQuest = () => studioLookup('questId', 'Quest', '@quests');
const studioScene = () => studioLookup('scene', 'Scene', 'scene');
const studioCount = () => studioNumber('count', 'Count', { initial: 1 });
const studioPoint = [
  studioNumber('x', 'X', { decimal: true }), studioNumber('y', 'Y', { decimal: true, initial: 0 }),
  studioNumber('z', 'Z', { decimal: true }), studioNumber('face', 'Facing', { decimal: true, optional: true }),
];
const studioPosition = () => studioObject('position', 'Position', studioPoint);
const studioPoints = () => studioRows('points', 'Spawn points', 'Point', studioPoint, 'Use walkable scene coordinates.');
const studioQuantity = (kind = 'item') => [studioLookup('itemId', 'Item', kind), studioCount()];
const studioReward = (kind) => studioObject('reward', 'Reward', studioQuantity(kind));

const studioObjectives = {
  kill: { label: 'Defeat monsters', fields: [studioLookup('spawnId', 'Spawn group', '@spawns'), studioNumber('killCount', 'Kill count', { initial: 1 })] },
  collect: { label: 'Collect items', fields: studioQuantity('bag') },
  deliver: { label: 'Deliver items', fields: [studioNpc(), studioText('action', 'NPC action key'), ...studioQuantity('bag')] },
  interact: { label: 'Interact with NPC', fields: [studioNpc(), studioText('action', 'NPC action key')] },
  explore: { label: 'Explore a location', fields: [studioScene(), studioPosition(), studioNumber('radius', 'Radius', { decimal: true })] },
};

const studioStates = [['available', 'Available'], ['active', 'Active'], ['ready', 'Ready to turn in'], ['completed', 'Completed']];
const studioCondition = {
  kind: 'condition',
  fields: {
    level: [studioNumber('minimumLevel', 'Minimum level', { initial: 1 })],
    quest: [studioQuest(), studioSelect('state', 'Quest state', studioStates, 'available')],
  },
};
const studioWhen = (key = 'when', label = 'Conditions') => studioList(key, label, 'Condition', studioCondition);

function studioActions(version) {
  const quest = [studioQuest()];
  const costs = studioRows('cost', 'Costs', 'Cost', studioQuantity());
  return {
    acceptQuest: { label: 'Accept quest', fields: quest },
    turnInQuest: { label: 'Turn in quest', fields: quest },
    ...(version >= 5 && { openMerchant: { label: 'Open merchant', fields: [studioLookup('merchantId', 'Merchant', '@merchants')] } }),
    ...(version >= 6 && {
      trainSkill: { label: 'Train skill', fields: [studioLookup('skillRowId', 'Skill rank', 'skill'), costs] },
      craft: { label: 'Craft recipe', fields: [costs, studioObject('output', 'Crafted item', studioQuantity('bag'))] },
    }),
    ...(version >= 7 && { startEncounter: { label: 'Start world encounter', fields: [studioLookup('encounterId', 'Encounter', '@encounters')] } }),
    ...(version >= 8 && { enterDungeon: { label: 'Enter dungeon', fields: [studioLookup('dungeonId', 'Dungeon', '@dungeons')] } }),
  };
}

function studioQuestField(version) {
  const briefing = studioText('briefing', 'Briefing', { multiline: true });
  const actions = [studioInteraction('acceptInteractionId', 'Accept interaction'), studioInteraction('turnInInteractionId', 'Turn-in interaction')];
  if (version <= 2) return studioObject('quest', 'Quest', [
    studioText('id', 'Quest ID'), studioNpc(), briefing,
    studioObject('objective', 'Kill objective', studioObjectives.kill.fields),
    studioReward(), studioObject('presentation', 'Client interactions', actions),
  ], { optional: true });
  return studioRows('quests', 'Quests', 'Quest', [
    studioText('id', 'Quest ID'), studioNpc(), briefing,
    studioList('objectives', 'Objectives', 'Objective', {
      kind: 'variant', label: 'Objective type', variants: studioObjectives, initial: 'kill', fields: [studioText('id', 'Objective ID')],
    }),
    studioObject('prerequisites', 'Prerequisites', [
      studioNumber('minimumLevel', 'Minimum level', { initial: 1 }),
      studioList('completedQuests', 'Required completed quests', 'Quest reference', studioLookup(null, 'Completed quest', '@quests')),
    ], { optional: true }),
    { key: 'repeatable', kind: 'check', label: 'Repeatable quest', optional: true },
    studioReward(), studioObject('presentation', 'Client interactions', [studioInteraction('briefInteractionId', 'Brief interaction'), ...actions]),
  ]);
}

function studioDialogueField(version) {
  return studioRows('dialogues', 'Dialogue', 'Dialogue', [
    studioText('id', 'Dialogue ID'), studioNpc(),
    studioRows('entries', 'Entry rules', 'Entry rule', [studioLookup('node', 'Entry node', '@nodes'), studioWhen()],
      'Rules run in order. The final entry must have no conditions.'),
    studioRows('nodes', 'Dialogue nodes', 'Node', [
      studioText('id', 'Node ID'), studioText('text', 'Dialogue text', { multiline: true }),
      studioRows('choices', 'Choices', 'Choice', [
        studioText('id', 'Choice ID'), studioText('text', 'Choice text'), studioLookup('next', 'Next node', '@nodes'),
        studioInteraction('interactionId', 'Choice interaction'), studioWhen(),
        { key: 'action', label: 'Choice action', kind: 'variant', variants: studioActions(version), optional: true, empty: 'Navigate only' },
      ]),
    ]),
  ], null, 'dialogue');
}

function studioSchema(version) {
  return [
    { label: 'Pack', fields: [studioText('id', 'Pack ID'),
      ...(version >= 2 ? [studioRows('dependencies', 'Dependencies', 'Dependency', [
        studioLookup('id', 'Required pack', '@packs'), studioNumber('schemaVersion', 'Required schema version'),
      ], 'Choose a pack from the base revision or enter its exact ID and schema version.')] : []),
    ] },
    { label: 'Placements', fields: [
      studioRows('npcs', 'NPCs', 'NPC', [
        studioText('id', 'NPC ID'), studioText('name', 'Display name'), studioScene(), studioPosition(),
        studioText('action', 'NPC action key'), studioObject('presentation', 'Client presentation', [
          studioLookup('npcTemplateId', 'NPC template', 'npc'), studioInteraction('interactionId', 'Opening interaction'),
        ]),
      ]),
      studioRows('spawns', 'Monster placements', 'Spawn group', [
        studioText('id', 'Spawn group ID'), studioScene(), studioLookup('monsterTemplateId', 'Monster template', 'monster'),
        studioNumber('population', 'Population', { initial: 1 }), studioNumber('respawnSeconds', 'Respawn (seconds)', { initial: 30 }),
        studioPoints(),
      ]),
    ] },
    { label: 'Quests', fields: [studioQuestField(version)] },
    ...(version >= 4 ? [{ label: 'Dialogue', fields: [studioDialogueField(version)] }] : []),
    ...(version >= 5 ? [{ label: 'Merchants', fields: [studioRows('merchants', 'Merchants', 'Merchant', [
      studioText('id', 'Merchant ID'), studioNpc(), studioWhen(),
      studioRows('offers', 'Offers', 'Offer', [
        studioLookup('commodityId', 'Stock commodity', 'commodity'), studioLookup('currencyItemId', 'Currency', 'currency'),
        studioNumber('unitPrice', 'Unit price', { initial: 1 }),
      ]),
    ], 'Link each merchant to an Open merchant action on its NPC in Dialogue.')] }] : []),
    ...(version >= 7 ? [{ label: 'World events', fields: [studioRows('encounters', 'Timed world encounters', 'Encounter', [
      studioText('id', 'Encounter ID'), studioScene(), studioLookup('monsterTemplateId', 'Monster template', 'monster'),
      studioNumber('population', 'Population', { initial: 1 }), studioPoints(),
      studioText('opensAt', 'Opens at (realm time)', { inputType: 'time', initial: '12:00' }),
      studioNumber('windowSeconds', 'Entry window (seconds)', { initial: 45 }),
      studioNumber('autoStartAfterSeconds', 'Automatic start after opening (seconds)', { initial: 15 }),
      studioNumber('durationSeconds', 'Duration (seconds)', { initial: 120 }),
      studioNumber('minimumLevel', 'Minimum level', { initial: 1 }),
      studioNumber('killsPerReward', 'Kills required for reward', { initial: 1 }), studioReward(),
    ])] }] : []),
    ...(version >= 8 ? [{ label: 'Dungeons', fields: [studioRows('dungeons', 'Dungeons', 'Dungeon', [
      studioText('id', 'Dungeon ID'), studioScene(),
      { ...studioSelect('partySize', 'Party size', [[1, 'Solo'], [2, 'Two players']], 1), optional: true },
      studioNumber('durationSeconds', 'Duration (seconds)', { initial: 120 }), studioWhen('entryWhen', 'Entry conditions'),
      studioRows('waves', 'Waves', 'Wave', [
        { ...studioLookup('monsterTemplateId', 'Monster template', 'monster'), bossWave: true }, studioPoints(),
      ], 'Add two ordered waves. Two-player dungeons use one boss at one point in wave 2.'),
      studioSelect('completion', 'Completion rule', [['defeatAllWaves', 'Defeat both waves'], ['defeatBoss', 'Defeat the boss']], 'defeatAllWaves'),
      studioSelect('return', 'Return destination', [['entryPoint', 'Entry point']], 'entryPoint'), studioReward(),
    ], 'Link a dungeon to an Enter dungeon action in Dialogue.', 'dungeon')] }] : []),
  ];
}

if (typeof module !== 'undefined' && module.exports) module.exports = { studioSchema, studioSchemaRange };
