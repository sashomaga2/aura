import { ROLE_PRESETS, type ActorContext, type ActorRole } from '../api/types';

interface RoleSwitcherProps {
  value: ActorContext;
  onChange: (next: ActorContext) => void;
}

const ALL_ROLES: ReadonlyArray<ActorRole> = ['Merchant', 'ComplianceOfficer', 'SupportAgent'];

export function RoleSwitcher({ value, onChange }: RoleSwitcherProps) {
  return (
    <section className="card role-switcher" aria-label="Simulated Actor Context">
      <div className="role-switcher-header">
        <div>
          <h2 className="section-title">Role &amp; Actor Context</h2>
          <p className="muted-text">
            Attached to every <code>/api/*</code> request via <code>X-Aura-Role</code> and{' '}
            <code>X-Aura-Actor</code>.
          </p>
        </div>
        <div className="header-pill-group" aria-label="Active Headers">
          <span className="header-pill">
            X-Aura-Role: <strong>{value.role}</strong>
          </span>
          <span className="header-pill">
            X-Aura-Actor: <strong>{value.actor || '(empty)'}</strong>
          </span>
        </div>
      </div>

      <div className="role-switcher-controls">
        <div className="preset-group" role="group" aria-label="Role Presets">
          {ROLE_PRESETS.map((preset) => {
            const isActive = value.role === preset.role && value.actor === preset.actor;
            return (
              <button
                key={preset.role}
                type="button"
                className={`btn btn-preset${isActive ? ' active' : ''}`}
                aria-pressed={isActive}
                onClick={() => onChange({ role: preset.role, actor: preset.actor })}
              >
                {preset.role} ({preset.actor})
              </button>
            );
          })}
        </div>

        <div className="actor-inputs">
          <label className="field-inline">
            <span>Role</span>
            <select
              aria-label="Active Role"
              value={value.role}
              onChange={(event) =>
                onChange({
                  role: event.target.value as ActorRole,
                  actor: value.actor,
                })
              }
            >
              {ALL_ROLES.map((role) => (
                <option key={role} value={role}>
                  {role}
                </option>
              ))}
            </select>
          </label>

          <label className="field-inline">
            <span>Actor ID</span>
            <input
              type="text"
              aria-label="Actor ID"
              value={value.actor}
              placeholder="e.g. merchant.alice"
              onChange={(event) =>
                onChange({
                  role: value.role,
                  actor: event.target.value,
                })
              }
            />
          </label>
        </div>
      </div>
    </section>
  );
}
