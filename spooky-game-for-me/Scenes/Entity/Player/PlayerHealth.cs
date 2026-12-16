using Godot;

// Simple, extensible player health component. Tracks current/max HP, applies a brief red damage
// flash and low-health tint, and triggers incapacitation on death (ready to expand later with
// bleeding, limb injuries, and medical items).
public partial class PlayerHealth : Node
{
	[Signal] public delegate void HealthChangedEventHandler(float currentHealth, float maxHealth);
	[Signal] public delegate void DamagedEventHandler(float amount, Node3D attacker);
	[Signal] public delegate void DiedEventHandler();

	[Export] public float MaxHealth = 150.0f;
	[Export] public float DamageFlashFadeSpeed = 2.4f;
	[Export] public float LowHealthTintThreshold = 0.40f;

	public float CurrentHealth { get; private set; }
	public float HealthNormalized => MaxHealth > 0.0f ? Mathf.Clamp(CurrentHealth / MaxHealth, 0.0f, 1.0f) : 0.0f;
	public bool IsDead { get; private set; }

	private Player3d _player;
	private ColorRect _damageFlashRect;
	private ColorRect _deathFadeRect;
	private Label _deathLabel;
	private float _flashAlpha;
	private float _deathFadeAlpha;

	public override void _Ready()
	{
		_player = GetParent() as Player3d;
		CurrentHealth = MaxHealth;
		BuildOverlay();
	}

	public override void _Process(double delta)
	{
		float dt = (float)delta;

		if (_flashAlpha > 0.0f)
			_flashAlpha = Mathf.Max(0.0f, _flashAlpha - DamageFlashFadeSpeed * dt);

		if (_damageFlashRect != null)
		{
			float lowHpAlpha = 0.0f;
			if (!IsDead && HealthNormalized < LowHealthTintThreshold)
			{
				float t = 1.0f - (HealthNormalized / Mathf.Max(LowHealthTintThreshold, 0.01f));
				lowHpAlpha = t * 0.22f;
			}
			_damageFlashRect.Color = new Color(0.55f, 0.04f, 0.04f, Mathf.Clamp(Mathf.Max(_flashAlpha, lowHpAlpha), 0.0f, 0.65f));
		}

		if (IsDead && _deathFadeRect != null)
		{
			_deathFadeAlpha = Mathf.MoveToward(_deathFadeAlpha, 0.92f, 1.25f * dt);
			_deathFadeRect.Color = new Color(0.05f, 0.01f, 0.01f, _deathFadeAlpha);
			if (_deathLabel != null)
				_deathLabel.Visible = _deathFadeAlpha > 0.45f;
		}
	}

	public void TakeDamage(float amount, Node3D attacker = null, string sourceName = "Attack")
	{
		if (IsDead || amount <= 0.0f)
			return;

		CurrentHealth = Mathf.Max(0.0f, CurrentHealth - amount);
		_flashAlpha = Mathf.Clamp(_flashAlpha + Mathf.Clamp(amount / 45.0f, 0.28f, 0.58f), 0.0f, 0.65f);

		EmitSignal(SignalName.Damaged, amount, attacker);
		EmitSignal(SignalName.HealthChanged, CurrentHealth, MaxHealth);

		if (CurrentHealth <= 0.0f)
		{
			IsDead = true;
			_player?.OnNeedBlackoutStarted(isFatalCollapse: true);
			EmitSignal(SignalName.Died);
		}
	}

	public void Heal(float amount)
	{
		if (IsDead || amount <= 0.0f)
			return;

		CurrentHealth = Mathf.Min(MaxHealth, CurrentHealth + amount);
		EmitSignal(SignalName.HealthChanged, CurrentHealth, MaxHealth);
	}

	private void BuildOverlay()
	{
		var layer = new CanvasLayer { Name = "HealthOverlay", Layer = 18 };
		AddChild(layer);

		_damageFlashRect = new ColorRect
		{
			Color = new Color(0.55f, 0.04f, 0.04f, 0.0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_damageFlashRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		layer.AddChild(_damageFlashRect);

		_deathFadeRect = new ColorRect
		{
			Color = new Color(0.05f, 0.01f, 0.01f, 0.0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_deathFadeRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		layer.AddChild(_deathFadeRect);

		_deathLabel = new Label
		{
			Text = "You did not survive the catacombs.",
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Visible = false,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_deathLabel.AddThemeFontSizeOverride("font_size", 28);
		_deathLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.78f, 0.74f, 0.95f));
		_deathLabel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		layer.AddChild(_deathLabel);
	}
}
