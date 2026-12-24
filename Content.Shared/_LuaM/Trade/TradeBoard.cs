/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using Content.Shared.CartridgeLoader;
using Robust.Shared.Serialization;

namespace Content.Shared._LuaM.Trade;

[Serializable, NetSerializable]
public enum TradeCategory : byte { Buy, Sell, Service, Crew, Freight, Request, Other }

[Serializable, NetSerializable]
public enum TradeAction : byte { Browse, Save, Close, Pay, Exit }

[Serializable, NetSerializable]
public sealed class TradeOffer(TradeCategory category, string title, string details, string place,
    string contact, int quantity, int price)
{
    public readonly TradeCategory Category = category;
    public readonly string Title = title;
    public readonly string Details = details;
    public readonly string Place = place;
    public readonly string Contact = contact;
    public readonly int Quantity = quantity;
    public readonly int Price = price;
    public int Total => checked(Price * Quantity);

    private static bool Valid(string? text, int max, bool optional = false, bool multiline = false)
    {
        if (text == null || text.Length > max || !optional && string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var c in text)
        {
            if (multiline && c == '\n')
                continue;
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                return false;
        }
        return true;
    }

    public bool IsValid() => Category <= TradeCategory.Other &&
        Valid(Title, 48) && Valid(Details, 400, true, true) && Valid(Place, 48, Category is not (TradeCategory.Buy or TradeCategory.Sell)) && Valid(Contact, 48) &&
        (Category is TradeCategory.Buy or TradeCategory.Sell || Quantity == 1) &&
        Quantity is >= 1 and <= 1000000 && Price >= 0 && (long)Quantity * Price <= int.MaxValue;
}

[Serializable, NetSerializable]
public sealed class TradePost(int id, TradeOffer offer, string author, string code, TimeSpan expires)
{
    public readonly int Id = id;
    public readonly TradeOffer Offer = offer;
    public readonly string Author = author;
    public readonly string Code = code;
    public readonly TimeSpan Expires = expires;
}

[Serializable, NetSerializable]
public sealed class TradeRequest(TradeAction action, int id = 0, TradeOffer? offer = null,
    int amount = 0, int fee = 0) : CartridgeMessageEvent
{
    public readonly TradeAction Action = action;
    public readonly int Id = id;
    public readonly TradeOffer? Offer = offer;
    public readonly int Amount = amount;
    public readonly int Fee = fee;
}

[Serializable, NetSerializable]
public sealed class TradeState(List<TradePost> posts, string code, int balance, int allowance,
    string status, bool rejected) : BoundUserInterfaceState
{
    public readonly List<TradePost> Posts = posts;
    public readonly string Code = code;
    public readonly int Balance = balance;
    public readonly int Allowance = allowance;
    public readonly string Status = status;
    public readonly bool Rejected = rejected;
}
