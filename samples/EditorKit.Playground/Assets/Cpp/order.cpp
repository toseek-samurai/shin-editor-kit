#include "pricing.hpp"

int quote(const Product& item, int requested) {
    const int units = requested < item.stock
        ? requested : item.stock;

    const int total = subtotal(item, units);
    if (total >= 500) {
        return total * 9 / 10;
    }
    return total;
}
