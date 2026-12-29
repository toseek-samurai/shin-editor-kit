import { Product, subtotal } from "./pricing";

const product: Product = { title: "Notebook", price: 12 };
const caption = product.title;
const total = subtotal(product, 3);
