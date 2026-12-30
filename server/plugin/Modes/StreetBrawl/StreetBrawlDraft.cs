using DeadworksManaged.Api;
using DeadworksManaged.Api.UI;
using DeadworksManaged.Game;

internal sealed class StreetBrawlDraft(LobbyState lobby, bool variantsEnabled)
{
	private readonly SlotState?[] _slots = new SlotState?[Players.MaxSlot];
	private readonly TeamItemVariant?[] _sentDraftVariant = new TeamItemVariant?[Players.MaxSlot];
	private uint _gameRulesProxyHandle = CBaseEntity.InvalidEntityHandle;
	private readonly HashSet<string> _reportedErrors = [];
	private readonly CorruptionRolls _rolls = new();

	public SavedDraft Save()
	{
		var saved = new SavedDraft { CorruptionRolls = new(_rolls.Results) };
		for (int slot = 0; slot < _slots.Length; slot++)
			if (_slots[slot] is { ProcessedItemHandles.Count: > 0 } state)
				saved.ProcessedItems[slot] = state.ProcessedItemHandles;
		return saved;
	}

	public void Restore(SavedDraft saved)
	{
		foreach (var (handle, won) in saved.CorruptionRolls)
			_rolls.Restore(handle, won);
		foreach (var (slot, handles) in saved.ProcessedItems)
			_slots[slot] = new SlotState { ProcessedItemHandles = handles };
	}

	public void ForgetSlot(int slot)
	{
		_slots[slot] = null;
		_sentDraftVariant[slot] = null;
	}

	public void Tick()
	{
		int? round = GetStreetBrawlRound();
		for (int slot = 0; slot < Players.MaxSlot; slot++)
		{
			try
			{
				if (!Players.IsConnected(slot) || Players.FromSlot(slot) is not { } controller
					|| controller.GetHeroPawn() is not { IsValid: true, TeamNum: 2 or 3 } pawn)
				{
					ForgetSlot(slot);
					continue;
				}
				var state = _slots[slot] ??= new SlotState();
				SyncDraftUi(slot, controller, pawn.TeamNum);
				ProcessDraft(slot, state, pawn, round);
				UpgradeEquippedItems(slot, state, pawn);
			}
			catch (Exception ex)
			{
				ReportError(ex);
			}
		}
	}

	private void ProcessDraft(int slot, SlotState state, CCitadelPlayerPawn pawn, int? round)
	{
		Schema.CCitadelPlayerPawn schema = pawn.Schema;
		Schema.ItemDraftRoundState_t draft = schema.m_ItemDraftRoundState;
		var options = draft.m_vecOptions;
		// Active item-draft phase means any previous round-end slow-mo should be over.
		if (options.Count > 0)
			EngineSettings.ResetHostTimescale();

		ItemState Observe(Schema.ItemDraftItem_t item, bool drafted)
		{
			if (variantsEnabled && !drafted)
				DraftVariants.ApplyToItem(lobby.GetTeamVariant(pawn.TeamNum), item);
			return new(item.m_unItemID, (int)item.m_nUpgradeBits);
		}
		var observed = new OptionState[options.Count];
		for (int i = 0; i < observed.Length; i++)
		{
			Schema.ItemDraftOption_t option = options[i];
			bool drafted = option.m_bHasBeenDrafted;
			observed[i] = new(Observe(option.m_Item, drafted), Observe(option.m_BonusItem1, drafted),
				Observe(option.m_BonusItem2, drafted), drafted);
		}
		if (observed.All(option => option is { Item.Id: 0, Bonus1.Id: 0, Bonus2.Id: 0 }))
			observed = [];

		uint draftId = draft.m_nID;
		string header = $"team={pawn.TeamNum} slot={slot} round={round ?? (int)draftId} draft={draftId}";
		if (observed.SequenceEqual(state.Observed) && (observed.Length == 0 || header == state.Header))
			return;
		(state.Observed, state.Header) = (observed, header);
		Console.WriteLine($"[BrawlVariants] {header} options=[{string.Join(", ", observed)}]");
	}

	private void SyncDraftUi(int slot, CCitadelPlayerController controller, int team)
	{
		var variant = variantsEnabled ? lobby.GetTeamVariant(team) : TeamItemVariant.Vanilla;
		if (controller.IsBot || _sentDraftVariant[slot] == variant || !UI.HasClientBootstrap(slot))
			return;
		// The bootstrap script registers this layout-less panel and overlays the native
		// corrupted item frame, which the native draft cards never render themselves.
		UI.Panel("sb_draft_variants").Set(controller.Recipients, "variant", variant.ToString().ToLowerInvariant());
		_sentDraftVariant[slot] = variant;
	}

	/// <summary>
	/// Valve's Street Brawl deal-grant path (m_BonusItem1 / m_BonusItem2) passes default
	/// normal upgrade bits to AddItem, ignoring the draft option's m_nUpgradeBits.
	/// Re-grant any newly equipped normal item on an Enhanced/Corrupted team with the
	/// team's active variant so secondary/tertiary deal items get full Enhanced/Corrupted
	/// stats, tooltips, and rolled penalties.
	/// </summary>
	private void UpgradeEquippedItems(int slot, SlotState state, CCitadelPlayerPawn pawn)
	{
		if (!variantsEnabled || !GameRules.IsValid || GameRules.GameState != EGameState.GameInProgress)
			return;
		var variant = lobby.GetTeamVariant(pawn.TeamNum);
		bool rare = variant == TeamItemVariant.Vanilla && lobby.RareCorruption;
		if (rare)
			variant = TeamItemVariant.Corrupted;
		if (variant == TeamItemVariant.Vanilla)
			return;

		// Skip allocating a list unless an unseen item needs upgrading.
		List<uint>? pending = null;
		foreach (var ability in pawn.AbilityComponent.Abilities)
		{
			if (!ability.IsValid || !ability.IsItem || state.ProcessedItemHandles.Contains(ability.EntityHandle))
				continue;
			uint handle = ability.EntityHandle;
			int bits = ability.UpgradeBits;
			if ((rare && !_rolls.Won(handle, Random.Shared)) || Variants.Apply(variant, bits) == bits)
				state.ProcessedItemHandles.Add(handle);
			else
				(pending ??= []).Add(handle);
		}

		foreach (uint handle in pending ?? [])
		{
			// Removing and re-granting the previous item can rebuild the ability list.
			if (!pawn.IsValid)
				return;
			var ability = pawn.AbilityComponent.Abilities.FirstOrDefault(a => a.IsValid && a.EntityHandle == handle && a.IsItem);
			if (ability is not { AbilityName: { Length: > 0 } name })
				continue;
			EAbilitySlot? imbued = FindImbuedSignatureSlot(pawn, ability);
			if (!pawn.RemoveAbility(ability))
				continue;

			bool Grant(TeamItemVariant grade)
			{
				bool enhanced = grade == TeamItemVariant.Enhanced, corrupted = grade == TeamItemVariant.Corrupted;
				var item = imbued is { } target
					? pawn.AddItem(name, target, enhanced: enhanced, corrupted: corrupted)
					: pawn.AddItem(name, enhanced: enhanced, corrupted: corrupted);
				if (item is not { IsValid: true })
					return false;
				state.ProcessedItemHandles.Add(item.EntityHandle);
				return true;
			}
			// Restore the ordinary award if the engine rejects the upgrade.
			string result = Grant(variant) ? $"upgraded to {variant}"
				: Grant(TeamItemVariant.Vanilla) ? $"could not become {variant}, restored" : "was lost";
			Console.WriteLine($"[BrawlVariants] Bonus/deal item '{name}' on slot={slot} team={pawn.TeamNum} {result}");
		}
	}

	private static EAbilitySlot? FindImbuedSignatureSlot(CCitadelPlayerPawn pawn, CCitadelBaseAbility item)
	{
		var imbued = item.ImbuedAbilities;
		foreach (var slot in new[] { EAbilitySlot.Signature1, EAbilitySlot.Signature2, EAbilitySlot.Signature3, EAbilitySlot.Signature4 })
			if (imbued.Count > 0 && pawn.AbilityComponent.GetAbilityBySlot(slot) is { IsValid: true } target
				&& imbued.Contains(target.AbilityName))
				return slot;
		return null;
	}

	private int? GetStreetBrawlRound()
	{
		try
		{
			var proxy = SchemaRegistry.Resolve<Schema.CCitadelGameRulesProxy>(_gameRulesProxyHandle)
				?? GameEntities.OfType<Schema.CCitadelGameRulesProxy>().FirstOrDefault();
			_gameRulesProxyHandle = proxy?.EntityHandle ?? CBaseEntity.InvalidEntityHandle;
			return proxy?.m_pGameRules is { IsValid: true } rules ? rules.m_tStreetBrawl.m_iRound : null;
		}
		catch (Exception ex)
		{
			ReportError(ex);
			return null;
		}
	}

	private void ReportError(Exception ex)
	{
		string message = $"{ex.GetType().Name}: {ex.Message}";
		if (_reportedErrors.Count < 32 && _reportedErrors.Add(message))
			Console.WriteLine($"[BrawlVariants] {message}");
	}

	private readonly record struct ItemState(uint Id, int Bits);

	private readonly record struct OptionState(ItemState Item, ItemState Bonus1, ItemState Bonus2, bool Drafted)
	{
		public override string ToString() => $"{Item.Id}:{Item.Bits}+{Bonus1.Id}:{Bonus1.Bits}+{Bonus2.Id}:{Bonus2.Bits}"
			+ (Drafted ? " drafted" : "");
	}

	private sealed class SlotState
	{
		public OptionState[] Observed = [];
		public string Header = "";
		public HashSet<uint> ProcessedItemHandles = [];
	}
}

internal sealed class SavedDraft
{
	/// <summary>Items already upgraded or checked, by player slot.</summary>
	public Dictionary<int, HashSet<uint>> ProcessedItems { get; set; } = [];
	public Dictionary<uint, bool> CorruptionRolls { get; set; } = [];
}
