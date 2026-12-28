#pragma once

struct Product {
    int price;
    int stock;
};

inline int subtotal(const Product& item, int units) {
    return item.price * units;
}
