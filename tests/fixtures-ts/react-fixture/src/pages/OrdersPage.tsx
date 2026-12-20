import { Layout } from '../components/Layout';
import { OrderList } from '@/features/orders';
import { useCustomers } from '@/hooks';

export default function OrdersPage() {
  const customers = useCustomers();
  return (
    <Layout>
      <OrderList />
      <p>{customers.length}</p>
    </Layout>
  );
}
