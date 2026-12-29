export interface Product {
    title: string;
    price: number;
}

export function subtotal(item: Product, quantity: number): number {
    return item.price * quantity;
}
