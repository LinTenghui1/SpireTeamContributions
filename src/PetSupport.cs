using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace SpireTeamContributions;

internal sealed class PetSupport : IDisposable
{
    private readonly Dictionary<Creature, Reserve> pets = new();

    internal void Gain(Creature pet, Origin source, int gained)
    {
        if (!pets.TryGetValue(pet, out var reserve))
            pets[pet] = reserve = new(pet);
        reserve.Stock.Add(source, gained);
    }

    internal Portion[]? Remaining(Creature pet) =>
        pets.TryGetValue(pet, out var reserve) && reserve.Stock.Total > 0 ? reserve.Stock.Shares() : null;

    public void Dispose()
    {
        foreach (var reserve in pets.Values) reserve.Dispose();
    }

    private sealed class Reserve : IDisposable
    {
        private readonly Creature pet;
        internal readonly Stock Stock = new();

        internal Reserve(Creature pet)
        {
            this.pet = pet;
            pet.CurrentHpChanged += Changed;
        }

        public void Dispose() => pet.CurrentHpChanged -= Changed;

        // Existing HP absorbs damage first. Losing the externally supplied HP elsewhere consumes it too.
        private void Changed(int oldHp, int hp) => Mod.Guard(() =>
        {
            if (hp < oldHp && hp < Stock.Total)
                Stock.Consume(Stock.Total - hp, false);
        });
    }
}
