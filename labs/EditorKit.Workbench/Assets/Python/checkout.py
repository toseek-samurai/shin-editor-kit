from pricing import unit_price


def invoice(quantity: int) -> int:
    price = unit_price(quantity)
    subtotal = quantity * price
    return subtotal - volume_discount(subtotal)


total = invoice(12)
