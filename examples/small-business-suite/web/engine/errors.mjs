/** Something the person at the screen can put right. `field` names the input it is about. */
export class CommandError extends Error {
  constructor(message, { field = null } = {}) {
    super(message);
    this.name = 'CommandError';
    this.field = field;
  }
}
