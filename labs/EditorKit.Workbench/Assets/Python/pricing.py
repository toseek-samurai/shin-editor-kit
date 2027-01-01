"""Shared pricing rules."""


def unit_price(quantity: int) -> int:
    return 20 if quantity >= 10 else 25


def volume_discount(subtotal: int) -> int:
    return subtotal // 10 if subtotal >= 200 else 0
