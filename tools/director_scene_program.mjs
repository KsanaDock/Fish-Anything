// This interpreter evaluates the scene language itself. Its programs never run in Node.js.
const MAX_CODE_BYTES = 12_000;
const MAX_TOKENS = 5_000;
const MAX_DEPTH = 40;
const MAX_STEPS = 24_000;
const MAX_OPERATIONS = 12;
const MAX_PARTS = 400;
const MAX_STRUCTURE_PARTS = 100;
const MAX_NUMBER = 1_000_000;
const MATH = new Map(Object.entries({
  abs: [1, Math.abs], ceil: [1, Math.ceil], cos: [1, Math.cos], floor: [1, Math.floor],
  max: [2, Math.max], min: [2, Math.min], round: [1, Math.round], sin: [1, Math.sin], sqrt: [1, Math.sqrt],
}));
const PRECEDENCE = new Map([
  ['||', 1], ['&&', 2], ['==', 3], ['!=', 3], ['===', 3], ['!==', 3],
  ['<', 4], ['<=', 4], ['>', 4], ['>=', 4], ['+', 5], ['-', 5], ['*', 6], ['/', 6], ['%', 6],
]);
const RESERVED = new Set(['structure', 'remove', 'box', 'ramp', 'let', 'const', 'if', 'else', 'for', 'PI', 'true', 'false', ...MATH.keys()]);
const ID = /^[a-z0-9][a-z0-9_-]{0,39}$/;
const TOP_PLACEMENT = /^top:([a-z0-9][a-z0-9_-]{0,39}):(0|[1-9][0-9]?)$/;
const COLOR = /^#[0-9a-f]{6}$/i;
const TOKEN = /(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?|[a-zA-Z_][a-zA-Z0-9_]*|===|!==|==|!=|<=|>=|\+\+|--|\+=|-=|\*=|\/=|&&|\|\||[{}();,=+*/%<>!\-]/y;

export class SceneProgramError extends Error {
  constructor(code, text, token) {
    super(token ? `${text}（第 ${token.line} 行，第 ${token.column} 列）` : text);
    this.name = 'SceneProgramError';
    this.code = code;
  }
}

function syntax(text, token) { return new SceneProgramError('scene_program_syntax', text, token); }
function limit(text, token) { return new SceneProgramError('scene_program_limit', text, token); }
function geometry(text, token) { return new SceneProgramError('scene_program_geometry', text, token); }

function lex(code) {
  const tokens = [];
  let offset = 0, line = 1, column = 1;
  const consume = () => {
    const c = code[offset++];
    if (c === '\n') { line++; column = 1; }
    else column++;
    return c;
  };
  while (offset < code.length) {
    const c = code[offset];
    if (/\s/u.test(c)) { consume(); continue; }
    if (code.startsWith('//', offset)) {
      while (offset < code.length && code[offset] !== '\n') consume();
      continue;
    }
    const pos = { line, column };
    if (code.startsWith('/*', offset)) {
      const end = code.indexOf('*/', offset + 2);
      if (end < 0) throw syntax('块注释缺少结束符。', pos);
      while (offset < end + 2) consume();
      continue;
    }
    if (tokens.length >= MAX_TOKENS) throw limit('场景代码太长，请简化脚本。', pos);
    if (c === "'" || c === '"') {
      consume();
      let value = '';
      while (offset < code.length && code[offset] !== c) {
        const char = consume();
        if (/[\p{Cc}\p{Cf}]/u.test(char)) throw syntax('字符串请写在一行内。', pos);
        if (char !== '\\') value += char;
        else {
          const escaped = consume();
          if (escaped !== c && escaped !== '\\') throw syntax('字符串只支持转义引号和反斜杠。', pos);
          value += escaped;
        }
        if (value.length > 120) throw limit('场景文本过长。', pos);
      }
      if (offset >= code.length) throw syntax('字符串缺少结束引号。', pos);
      consume();
      tokens.push({ ...pos, kind: 'string', value });
      continue;
    }
    TOKEN.lastIndex = offset;
    const match = TOKEN.exec(code);
    if (!match) throw syntax('场景语言不支持这个符号。', pos);
    const text = match[0];
    offset += text.length;
    column += text.length;
    if (/^[\d.]/.test(text)) {
      const value = Number(text);
      if (!Number.isFinite(value) || Math.abs(value) > MAX_NUMBER) throw limit('数字超过场景语言范围。', pos);
      tokens.push({ ...pos, kind: 'number', value });
    } else tokens.push({ ...pos, kind: /^[a-z_]/i.test(text) ? 'identifier' : 'symbol', value: text });
  }
  tokens.push({ line, column, kind: 'end' });
  return tokens;
}

class Parser {
  constructor(tokens) { this.tokens = tokens; this.cursor = 0; }
  peek() { return this.tokens[this.cursor]; }
  next() { return this.tokens[this.cursor++]; }
  is(value) { return this.peek().kind !== 'string' && this.peek().value === value; }
  take(value) { return this.is(value) ? this.next() : null; }
  need(value) {
    if (!this.is(value)) throw syntax(`此处应写 ${value}。`, this.peek());
    return this.next();
  }

  end() {
    if (this.take(';') || this.is('}') || this.peek().kind === 'end' || this.peek().line > this.tokens[this.cursor - 1].line) return;
    throw syntax('语句末尾需要分号。', this.peek());
  }

  identifier() {
    const token = this.peek();
    if (token.kind !== 'identifier' || RESERVED.has(token.value)) throw syntax('这里需要一个变量名。', token);
    return this.next();
  }

  declaration(depth) {
    const token = this.next(), name = this.identifier();
    this.need('=');
    return { type: 'declare', token, name: name.value, mutable: token.value === 'let', value: this.expression(depth) };
  }

  assignment(depth) {
    const token = this.identifier(), op = this.next();
    if (op.value === '++' || op.value === '--')
      return { type: 'assign', token, op: op.value === '++' ? '+=' : '-=', value: { type: 'literal', token, value: 1 } };
    if (op.kind !== 'symbol' || !['=', '+=', '-=', '*=', '/='].includes(op.value))
      throw syntax('只能给变量赋值或用已支持的建造语句。', op);
    return { type: 'assign', token, op: op.value, value: this.expression(depth) };
  }

  body(depth, atTop = false) {
    if (depth > MAX_DEPTH) throw limit('代码嵌套层数过多。', this.peek());
    if (!atTop) this.need('{');
    const statements = [];
    while (!this.is('}') && this.peek().kind !== 'end') {
      if (!this.take(';')) statements.push(this.statement(depth));
    }
    if (!atTop) this.need('}');
    else if (this.peek().kind !== 'end') throw syntax('多余的右大括号。', this.peek());
    return statements;
  }

  statement(depth) {
    const token = this.peek(), next = depth + 1;
    if (this.take('if')) {
      this.need('(');
      const condition = this.expression(next);
      this.need(')');
      const yes = this.body(next);
      let no = [];
      if (this.take('else')) no = this.is('if') ? [this.statement(next)] : this.body(next);
      return { type: 'if', token, condition, yes, no };
    }
    if (this.take('for')) {
      this.need('(');
      if (!this.is('let')) throw syntax('for 的初始化需要 let 变量。', this.peek());
      const initial = this.declaration(next);
      this.need(';');
      const condition = this.expression(next);
      this.need(';');
      const update = this.assignment(next);
      this.need(')');
      return { type: 'for', token, initial, condition, update, body: this.body(next) };
    }
    if (this.take('structure')) return { type: 'structure', token, args: this.arguments(next), body: this.body(next) };
    if ((token.kind === 'identifier') && ['box', 'ramp', 'remove'].includes(token.value)) {
      this.next();
      const args = this.arguments(next);
      this.end();
      return { type: token.value, token, args };
    }
    const statement = this.is('let') || this.is('const') ? this.declaration(next) : this.assignment(next);
    this.end();
    return statement;
  }

  arguments(depth) {
    this.need('(');
    const args = [];
    if (!this.is(')')) {
      do {
        if (args.length >= 8) throw syntax('参数数量过多。', this.peek());
        args.push(this.expression(depth));
      } while (this.take(','));
    }
    this.need(')');
    return args;
  }

  expression(depth, minimum = 1) {
    if (depth > MAX_DEPTH) throw limit('表达式嵌套层数过多。', this.peek());
    const token = this.next();
    let left;
    if (token.kind === 'number' || token.kind === 'string') left = { type: 'literal', token, value: token.value };
    else if (token.kind === 'identifier') {
      if (MATH.has(token.value)) left = { type: 'math', token, args: this.arguments(depth + 1) };
      else left = { type: 'get', token };
    } else if (token.value === '(') {
      left = this.expression(depth + 1);
      this.need(')');
    } else if (['!', '-', '+'].includes(token.value)) {
      left = { type: 'unary', token, value: this.expression(depth + 1, 7) };
    } else throw syntax('此处需要数字、字符串或表达式。', token);
    for (;;) {
      const op = this.peek();
      const precedence = op.kind === 'symbol' ? PRECEDENCE.get(op.value) : undefined;
      if (!precedence || precedence < minimum) return left;
      this.next();
      left = { type: 'binary', token: op, left, right: this.expression(depth + 1, precedence + 1) };
    }
  }
}

class Scope {
  constructor(parent) { this.parent = parent; this.values = new Map(); }
  find(token) {
    for (let scope = this; scope; scope = scope.parent) {
      const entry = scope.values.get(token.value);
      if (entry) return entry;
    }
    throw syntax('变量还没有定义。', token);
  }
  declare(name, entry, token) {
    if (this.values.has(name)) throw syntax('同一个代码块内不能重复定义变量。', token);
    this.values.set(name, entry);
  }
}

function number(value, token) {
  if (typeof value !== 'number' || !Number.isFinite(value)) throw geometry('场景参数需要有限数值。', token);
  if (Math.abs(value) > MAX_NUMBER) throw limit('计算结果超过场景语言范围。', token);
  return value;
}

function binary(op, left, right, token) {
  if (op === '==' || op === '===') return left === right;
  if (op === '!=' || op === '!==') return left !== right;
  if (op === '+' && (typeof left === 'string' || typeof right === 'string')) {
    const text = String(left) + String(right);
    if (text.length > 120) throw limit('拼接出的场景文本过长。', token);
    return text;
  }
  const a = number(left, token), b = number(right, token);
  switch (op) {
    case '<': return a < b;
    case '<=': return a <= b;
    case '>': return a > b;
    case '>=': return a >= b;
    case '+': return number(a + b, token);
    case '-': return number(a - b, token);
    case '*': return number(a * b, token);
    case '/': return number(a / b, token);
    case '%': return number(a % b, token);
  }
}

function measured(value, min, max, text, token) {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < min || value > max)
    throw geometry(text, token);
  return Math.round(value * 1000) / 1000;
}

function validId(id, token) {
  if (typeof id !== 'string' || !ID.test(id))
    throw geometry('结构 ID 须以小写英文字母或数字开头，最多 40 字符，可含下划线和连字符。', token);
  return id;
}

class LayoutProgram {
  operations = [];
  ids = new Set();
  pieces = 0;
  steps = 0;

  step(token) {
    if (++this.steps > MAX_STEPS) throw limit('场景代码计算量超过上限，请缩短循环。', token);
  }

  evaluate(node, scope, depth = 0) {
    const { token } = node;
    this.step(token);
    if (depth > MAX_DEPTH) throw limit('表达式嵌套层数过多。', token);
    const evalChild = child => this.evaluate(child, scope, depth + 1);
    switch (node.type) {
      case 'literal': return node.value;
      case 'get': return scope.find(token).value;
      case 'math': {
        const [count, math] = MATH.get(token.value);
        if (node.args.length !== count) throw syntax('数学函数参数数量不正确。', token);
        return number(math(...node.args.map(arg => number(evalChild(arg), token))), token);
      }
      case 'unary': {
        const value = evalChild(node.value);
        if (token.value === '!') return !value;
        return token.value === '-' ? -number(value, token) : number(value, token);
      }
      case 'binary': {
        const left = evalChild(node.left);
        if (token.value === '&&') return !!left && !!evalChild(node.right);
        if (token.value === '||') return !!left || !!evalChild(node.right);
        return binary(token.value, left, evalChild(node.right), token);
      }
    }
  }

  reserve(id, token) {
    if (this.operations.length >= MAX_OPERATIONS) throw limit('一次最多修改 12 个结构。', token);
    if (this.ids.has(id)) throw geometry('同一段代码中每个结构 ID 只能修改一次。', token);
    this.ids.add(id);
  }

  run(statements, scope, target = null) {
    for (const statement of statements) this.execute(statement, scope, target);
  }

  execute(statement, scope, target) {
    const { token } = statement;
    this.step(token);
    switch (statement.type) {
      case 'declare':
        scope.declare(statement.name, { mutable: statement.mutable, value: this.evaluate(statement.value, scope) }, token);
        return;
      case 'assign': {
        const entry = scope.find(token);
        if (!entry.mutable) throw syntax('不能修改 const 或内置值。', token);
        const value = this.evaluate(statement.value, scope);
        entry.value = statement.op === '=' ? value : binary(statement.op[0], entry.value, value, token);
        return;
      }
      case 'if':
        this.run(this.evaluate(statement.condition, scope) ? statement.yes : statement.no, new Scope(scope), target);
        return;
      case 'for': {
        const loop = new Scope(scope);
        this.execute(statement.initial, loop, target);
        while (this.evaluate(statement.condition, loop)) {
          this.run(statement.body, new Scope(loop), target);
          this.execute(statement.update, loop, target);
        }
        return;
      }
      case 'structure': {
        if (target) throw syntax('结构内只允许构件和计算。', token);
        const [id, name, placement = 'near'] = statement.args.map(arg => this.evaluate(arg, scope));
        if (!statement.args.length || statement.args.length > 3) throw syntax('structure 可接收 ID、名称和放置方式。', token);
        validId(id, token);
        if (name !== undefined && (typeof name !== 'string' || !name.trim() || name.length > 40 || /[\p{Cc}\p{Cf}<>]/u.test(name)))
          throw geometry('结构名称必须在 1 到 40 个字符以内。', token);
        const top = typeof placement === 'string' ? TOP_PLACEMENT.exec(placement) : null;
        if (placement !== 'near' && placement !== 'aim' && !top)
          throw geometry('放置方式可用 near、aim 或 top:<已有结构ID>:<顶部部件索引>，索引从 0 开始。', token);
        if (top?.[1] === id) throw geometry('新建筑不能附着到自身。请填写底座结构的 ID。', token);
        this.reserve(id, token);
        const parts = [];
        this.run(statement.body, new Scope(scope), parts);
        if (!parts.length) throw geometry('结构至少需要一个构件。', token);
        this.operations.push({ op: 'put', id, ...(name === undefined ? {} : { name: name.trim() }), placement, parts });
        return;
      }
      case 'remove': {
        if (target || statement.args.length !== 1) throw syntax('remove 只能在结构外使用，并接收一个结构 ID。', token);
        const id = validId(this.evaluate(statement.args[0], scope), token);
        this.reserve(id, token);
        this.operations.push({ op: 'remove', id });
        return;
      }
      case 'box':
      case 'ramp': {
        if (!target) throw syntax('构件请放在 structure 代码块里。', token);
        if (target.length >= MAX_STRUCTURE_PARTS || this.pieces >= MAX_PARTS)
          throw limit('构件数量超过上限。每个结构最多 100 件，一段代码最多 400 件。', token);
        const [px, py, pz, w, h, d, color, angle = 0] = statement.args.map(arg => this.evaluate(arg, scope));
        if (statement.args.length < 7 || statement.args.length > 8) throw syntax('构件需要坐标、长宽高、颜色和可选的旋转角度。', token);
        if (typeof color !== 'string' || !COLOR.test(color)) throw geometry('颜色请使用 #rrggbb。', token);
        const position = '构件的 x、z 坐标需在 ±64 米内，y 需在 -4 至 80 米。';
        const x = measured(px, -64, 64, position, token);
        const y = measured(py, -4, 80, position, token);
        const z = measured(pz, -64, 64, position, token);
        const dimensions = '构件宽、高、深需在 0.1 至 60 米。';
        const width = measured(w, .1, 60, dimensions, token);
        const height = measured(h, .1, 60, dimensions, token);
        const depth = measured(d, .1, 60, dimensions, token);
        const yaw = measured(angle, -3600, 3600, '构件旋转需在 ±3600 度内。', token) % 360;
        target.push({ shape: statement.type, x, y, z, width, height, depth, ...(yaw ? { yaw } : {}), color: color.toLowerCase() });
        this.pieces++;
        return;
      }
    }
  }
}

export function compileSceneProgram(code) {
  if (typeof code !== 'string' || !code.trim()) throw syntax('请输入场景代码。');
  if (Buffer.byteLength(code, 'utf8') > MAX_CODE_BYTES) throw limit('场景代码超过 12000 字节。');
  const statements = new Parser(lex(code)).body(0, true);
  const program = new LayoutProgram();
  const scope = new Scope();
  for (const [name, value] of Object.entries({ PI: Math.PI, true: true, false: false }))
    scope.declare(name, { mutable: false, value });
  program.run(statements, scope);
  if (!program.operations.length) throw geometry('场景代码没有产生任何场景操作。');
  return { operations: program.operations };
}
