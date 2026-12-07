'use strict';

const studioRecord = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const studioButton = (label, action, attrs) => h('button', {
  type: 'button', class: 'btn secondary sm', onclick: action, ...attrs,
}, label);

// Only new entries receive defaults. Existing fields, including optional fields, survive a mode switch.
function studioInitial(field) {
  if (field.optional) return undefined;
  if (field.kind === 'list') return [];
  if (field.kind === 'object') return studioNewObject(field.fields);
  if (field.kind === 'condition') return studioNewObject(field.fields.level);
  if (field.kind === 'variant')
    return { type: field.initial, ...studioNewObject([...field.fields, ...field.variants[field.initial].fields]) };
  return field.initial ?? (field.kind === 'number' ? undefined : '');
}

function studioNewObject(fields) {
  return Object.fromEntries(fields.map(field => [field.key, studioInitial(field)]).filter(([, value]) => value !== undefined));
}

function studioValue(value, key, changed) {
  return {
    get: () => value[key],
    set: next => {
      if (next === undefined && !Array.isArray(value)) delete value[key];
      else value[key] = next;
      changed();
    },
  };
}

function studioFields(fields, value, context, path) {
  const scope = fields.some(field => field.key === 'npcId') ? { ...context, npcOwner: value } : context;
  return h('div', { class: 'studio-fields' }, fields.map(field =>
    studioRenderField(field, studioValue(value, field.key, scope.changed), scope, path ? path + '.' + field.key : field.key, value)));
}

function studioRenderField(field, binding, ctx, path, owner) {
  if (field.kind === 'list') return studioListField(field, binding, ctx, path);
  if (field.kind === 'object') return studioObjectField(field, binding, ctx, path);
  if (field.kind === 'variant' || field.kind === 'condition') return studioVariantField(field, binding, ctx, path);
  return studioInput(field, binding, ctx, path, owner);
}

function studioObjectField(field, binding, ctx, path) {
  if (binding.get() == null) {
    const host = h('div', { class: 'studio-wide field', 'data-studio-path': path }, studioButton('Add ' + field.label, () => {
      binding.set(studioNewObject(field.fields));
      host.replaceWith(studioObjectField(field, binding, ctx, path));
      ctx.focusPath(path);
    }));
    return host;
  }
  const value = binding.get();
  if (!studioRecord(value)) return studioShapeError(field.label, path, 'an object');
  const scope = field.context ? { ...ctx, [field.context]: value } : ctx;
  const fields = studioFields(field.fields, value, scope, path);
  return h('fieldset', { class: 'studio-group studio-wide', 'data-studio-path': path },
    h('legend', null, field.label), fields,
    field.optional && studioButton('Remove ' + field.label, async event => {
      const control = event.currentTarget;
      if (!await ctx.confirm('Remove ' + field.label + ' from this draft?', 'Remove ' + field.label, control)) return;
      binding.set(undefined);
      const replacement = studioObjectField(field, binding, ctx, path);
      control.closest('fieldset').replaceWith(replacement);
      replacement.querySelector('button').focus();
    }));
}

function studioListField(field, binding, ctx, path) {
  if (binding.get() != null && !Array.isArray(binding.get())) return studioShapeError(field.label, path, 'a list');
  const rows = h('div', { class: 'stack studio-rows' });
  const group = h('section', { class: 'studio-wide studio-list', 'aria-label': field.label, 'data-studio-path': path },
    h('h3', null, field.label), field.hint && h('p', { class: 'hint' }, field.hint), rows);
  const add = studioButton('Add ' + field.singular, () => {
    const entries = binding.get() ?? [];
    const draft = studioInitial(field.entry) ?? '';
    entries.push(draft);
    binding.set(entries);
    draw(entries.length - 1);
  });
  group.append(add);
  function draw(openIndex, focus = true) {
    const entries = binding.get() ?? [];
    rows.replaceChildren(...entries.map((entry, index) => studioListRow(field, binding, ctx, path, index, entry, draw)));
    if (!entries.length) rows.append(h('p', { class: 'hint' }, 'No entries.'));
    if (openIndex != null) studioOpenRow(rows.children[openIndex]);
    if (focus) (rows.children[openIndex]?.querySelector('input,textarea,select,summary') ?? add).focus();
  }
  draw(null, false);
  return group;
}

function studioListRow(field, binding, ctx, path, index, entry, draw) {
  const entries = binding.get();
  const rowPath = path + '[' + index + ']';
  const scope = { ...ctx, rowIndex: index };
  const summary = h('summary');
  const update = value => {
    summary.textContent = [field.singular + ' ' + (index + 1), ...studioEntryDetails(field, value)].filter(Boolean).join(' · ');
  };
  update(entry);
  const scoped = { ...scope, changed: () => {
    update(entries[index]);
    ctx.changed();
  } };
  const move = offset => {
    const target = index + offset;
    [entries[index], entries[target]] = [entries[target], entries[index]];
    ctx.changed();
    draw(target);
  };
  const remove = async event => {
    if (!await ctx.confirm('Remove ' + summary.textContent + ' from this draft?', 'Remove entry', event.currentTarget)) return;
    entries.splice(index, 1);
    ctx.changed();
    draw(entries.length ? Math.min(index, entries.length - 1) : null);
  };
  const row = h('details', { class: 'studio-row', 'data-studio-path': rowPath }, summary);
  function open() {
    if (!row.open || row.childElementCount > 1) return;
    row.append(h('div', { class: 'stack studio-row-body' },
      studioRenderField(field.entry, studioValue(entries, index, scoped.changed), scoped, rowPath),
      h('div', { class: 'row' },
        studioButton('Move up', () => move(-1), { disabled: index === 0 }),
        studioButton('Move down', () => move(1), { disabled: index === entries.length - 1 }),
        studioButton('Remove ' + field.singular, remove))));
  }
  row.addEventListener('toggle', open);
  row.addEventListener('studio-open', open);
  return row;
}

function studioEntryDetails(field, value) {
  if (typeof value === 'string') return [value];
  if (!studioRecord(value)) return [];
  if (value.text) return [value.id, value.text];
  if (value.itemId != null && value.count != null) return [value.count + ' × item ' + value.itemId];
  if (value.commodityId != null) return ['Commodity ' + value.commodityId, value.unitPrice != null && 'Price ' + value.unitPrice];
  if (value.monsterTemplateId != null) return ['Monster ' + value.monsterTemplateId];
  if ([value.x, value.y, value.z].every(Number.isFinite)) return [[value.x, value.y, value.z].join(', ')];
  return [value.id ?? value.node, field.entry.variants?.[value.type]?.label];
}

function studioOpenRow(row) {
  row.open = true;
  row.dispatchEvent(new Event('studio-open'));
}

function studioShapeError(label, path, expected) {
  return h('p', { class: 'form-error studio-wide', 'data-studio-path': path },
    label + ' expects ' + expected + '. Correct the value in Advanced JSON.');
}

function studioVariantField(field, binding, ctx, path) {
  const condition = field.kind === 'condition';
  const variants = condition ? {
    level: { label: 'Minimum level', fields: field.fields.level },
    quest: { label: 'Quest state', fields: field.fields.quest },
  } : field.variants;
  const host = h('div', { class: 'studio-wide studio-variant', 'data-studio-path': path });
  const value = binding.get();
  if (value != null && !studioRecord(value)) return studioShapeError(field.label, path, 'an object');
  const current = condition ? (value?.questId != null || value?.state != null ? 'quest' : 'level') : value?.type ?? '';
  const choices = [...(field.optional ? [['', field.empty]] : []), ...Object.entries(variants).map(([key, v]) => [key, v.label])];
  const label = condition ? 'Condition type' : field.label;
  const select = studioSelectInput(label, path + '-type', choices, current, type => {
    const next = studioChangeVariant(value, field, variants, condition, type);
    binding.set(next);
    host.replaceWith(studioVariantField(field, binding, ctx, path));
    document.getElementById(studioFieldId(path + '-type'))?.focus();
  });
  const active = Object.hasOwn(variants, current) ? variants[current] : null;
  host.append(select);
  if (value && active) host.append(studioFields([...(condition ? [] : field.fields ?? []), ...active.fields], value, ctx, path));
  if (current && !active) host.append(studioShapeError(label, path, 'a supported type'));
  return host;
}

function studioChangeVariant(value, field, variants, condition, type) {
  if (!type) return undefined;
  const next = { ...value };
  const previous = condition ? (next.questId != null || next.state != null ? 'quest' : 'level') : next.type;
  const fields = variants[type].fields;
  if (Object.hasOwn(variants, previous))
    for (const old of variants[previous].fields)
      if (!fields.some(field => field.key === old.key)) delete next[old.key];
  if (!condition) next.type = type;
  for (const [key, initial] of Object.entries(studioNewObject([...(!condition ? field.fields ?? [] : []), ...fields])))
    if (!Object.hasOwn(next, key)) next[key] = initial;
  return next;
}

const studioFieldId = path => 'studio-' + path;
function studioLabeled(label, path, input, extra) {
  return h('div', { class: 'field', 'data-studio-path': path },
    h('label', { class: 'label', for: input.id }, label), input, extra);
}

function studioSelectInput(label, path, choices, current, change) {
  const input = h('select', { class: 'input', id: studioFieldId(path), onchange: event => {
    const choice = choices.find(([value]) => String(value) === event.target.value);
    if (choice) change(choice[0]);
  } }, choices.map(([value, text]) => h('option', { value }, text)));
  if (!choices.some(([value]) => value === current))
    input.prepend(h('option', { value: String(current ?? ''), disabled: true }, current == null ? 'Choose an option' : 'Unsupported value'));
  input.value = String(current ?? '');
  return studioLabeled(label, path, input);
}

function studioInput(field, binding, ctx, path, owner) {
  const value = binding.get();
  if (field.kind === 'select') return studioSelectInput(field.label, path, field.choices, value ?? field.initial, next => {
    binding.set(next);
    if (field.key === 'partySize') {
      owner.completion = next === 2 ? 'defeatBoss' : 'defeatAllWaves';
      ctx.changed();
      const control = document.getElementById(studioFieldId(path.replace(/partySize$/, 'completion')));
      if (control) control.value = owner.completion;
    }
  });
  if (field.kind === 'check') {
    if (value != null && typeof value !== 'boolean') return studioShapeError(field.label, path, 'a boolean');
    return h('label', { class: 'check field', 'data-studio-path': path },
      h('input', { type: 'checkbox', checked: value === true, onchange: event => binding.set(event.target.checked) }), field.label);
  }
  if (value != null && typeof value !== (field.kind === 'text' ? 'string' : 'number'))
    return studioShapeError(field.label, path, field.kind === 'text' ? 'text' : 'a number');
  const input = h(field.multiline ? 'textarea' : 'input', {
    id: studioFieldId(path), class: 'input', type: field.inputType ?? (field.kind === 'number' ? 'number' : 'text'),
    step: field.kind === 'number' ? (field.decimal ? 'any' : '1') : null, rows: field.multiline ? 4 : null,
    spellcheck: field.multiline || field.key === 'name' || field.key === 'text' ? null : 'false',
    oninput: event => {
      const input = event.target;
      const next = field.kind === 'number' ? (Number.isFinite(input.valueAsNumber) ? input.valueAsNumber : undefined) : input.value;
      binding.set(next ?? (Array.isArray(owner) ? null : undefined));
    },
  });
  input.value = value ?? '';
  const search = field.lookup && studioFinder(field, ctx, path, owner, row => {
    binding.set(row.id);
    input.value = row.id;
    if (field.lookup === '@packs') {
      owner.schemaVersion = row.version;
      ctx.changed();
      const control = document.getElementById(studioFieldId(path.replace(/\.id$/, '.schemaVersion')));
      if (control) control.value = row.version;
    }
    input.focus();
  });
  const wrapper = studioLabeled(field.label, path, input, search);
  if (field.multiline) wrapper.classList.add('studio-wide');
  return wrapper;
}
