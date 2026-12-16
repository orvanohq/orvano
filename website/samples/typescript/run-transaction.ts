// Places an order in one server transaction with the TypeScript SDK: the order, its two items, the product's stock
// and the cart all change together, or none of them does. Run it on your server with Node 26:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... ORVANO_API_KEY=ork_... \
//   PRODUCT_ID=... CART_ID=... node run-transaction.ts
// The key needs the scope database.write (and database.read for the first read). It assumes tables orders (total),
// order_items (order_id, a relation to orders; sku; quantity), products (sku, stock) and carts.
import { createAdminClient, OrvanoApiError } from "orvano/server";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
const apiKey = process.env.ORVANO_API_KEY;
const productId = process.env.PRODUCT_ID;
const cartId = process.env.CART_ID;
if (!url || !project || !apiKey || !productId || !cartId) {
  console.error(
    "Set ORVANO_URL, ORVANO_PROJECT, ORVANO_API_KEY (a server key), PRODUCT_ID and CART_ID first.",
  );
  process.exit(1);
}

const admin = createAdminClient({ url, project, apiKey });

// Read the stock first: a transaction has no reads and no arithmetic, so the guard below makes sure nobody else
// changed it in between.
const product = await admin.row.get("default", "products", productId);
const stock = Number(product.stock);
if (stock < 2) {
  console.error("Not enough stock.");
  process.exit(1);
}

try {
  const { results } = await admin.transaction.run(
    "default",
    {
      steps: [
        { op: "create", table: "orders", ref: "order", data: { total: 40 } },
        {
          op: "create_many",
          table: "order_items",
          rows: [
            { order_id: { $ref: "order" }, sku: "lamp", quantity: 1 },
            { order_id: { $ref: "order" }, sku: "bulb", quantity: 1 },
          ],
          select: "id",
        },
        {
          op: "update",
          table: "products",
          row_id: productId,
          data: { stock: stock - 2 },
          filter: `stock.eq.${String(stock)}`,
        },
        { op: "delete", table: "carts", row_id: cartId },
      ],
    },
    // The same key on a retry answers the first result instead of placing a second order.
    { idempotencyKey: `order-${cartId}` },
  );
  console.log(`Placed order ${String(results[0]?.row?.id)}`);
} catch (error) {
  if (error instanceof OrvanoApiError && error.code === "db.condition_failed") {
    // Someone changed the stock first: nothing was written. Read it again and try once more.
    console.error("The stock changed meanwhile, nothing was written.");
    process.exit(1);
  }
  throw error;
}
