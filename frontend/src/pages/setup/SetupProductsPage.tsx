import { Fragment, useState, useEffect } from 'react';
import { getProducts, createProduct, updateProduct, deleteProduct, errorMessage } from '../../api/client';
import type { Product } from '../../api/client';
import ConfirmPanel from '../../components/ConfirmPanel';
import { useLocale } from '../../i18n/LocaleContext';

const CURRENCIES = ['USD', 'INR', 'EUR', 'GBP'];
const EMPTY: Omit<Product,'id'> = { name:'', description:'', category:'', price:0, currency:'USD', stock:0, vendorId:'', imageUrl:'', tags:[] };

export default function SetupProductsPage() {
  const { t, formatCurrency } = useLocale();
  const [products, setProducts] = useState<Product[]>([]);
  const [form, setForm] = useState<Omit<Product,'id'>>(EMPTY);
  const [editId, setEditId] = useState<string|null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState<string | null>(null);

  async function load() { try { setProducts(await getProducts()); } catch { /* ignore */ } }
  useEffect(() => { load(); }, []);

  function field(k: keyof typeof form) {
    return { disabled: busy, value: String((form as Record<string,unknown>)[k] ?? ''), onChange: (e: React.ChangeEvent<HTMLInputElement>) => setForm(f => ({ ...f, [k]: k === 'price' || k === 'stock' ? Number(e.target.value) : e.target.value })) };
  }

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    setError('');
    try {
      if (editId) { await updateProduct(editId, form); } else { await createProduct(form); }
      setForm(EMPTY); setEditId(null); load();
    } catch (e) { setError(errorMessage(e)); }
  }

  async function handleDelete(id: string) {
    setBusy(true);
    setError('');
    try {
      await deleteProduct(id);
      if (editId === id) { setEditId(null); setForm(EMPTY); }
      await load();
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); setConfirmingDelete(null); }
  }

  // Keep a stored currency that is not in the list selectable, so editing never silently changes it.
  const currencies = CURRENCIES.includes(form.currency) ? CURRENCIES : [...CURRENCIES, form.currency];

  return (
    <div data-testid="setup-products-page">
      <h1>{t('setup.products.title')}</h1>
      {error && <div className="error" role="alert" data-testid="product-form-error">{error}</div>}
      <form onSubmit={handleSubmit} data-testid="product-form" className="setup-form">
        <input data-testid="product-form-name" placeholder={t('setup.products.form.name')} required {...field('name')} />
        <input data-testid="product-form-description" placeholder={t('setup.products.form.description')} {...field('description')} />
        <input data-testid="product-form-category" placeholder={t('setup.products.form.category')} {...field('category')} />
        <input data-testid="product-form-price" placeholder={t('setup.products.form.price')} type="number" step="0.01" {...field('price')} />
        <select
          data-testid="product-form-currency"
          aria-label={t('setup.products.form.currency')}
          value={form.currency}
          disabled={busy}
          onChange={e => setForm(f => ({ ...f, currency: e.target.value }))}
        >
          {currencies.map(c => <option key={c} value={c}>{c}</option>)}
        </select>
        <input data-testid="product-form-stock" placeholder={t('setup.products.form.stock')} type="number" {...field('stock')} />
        <input data-testid="product-form-vendor-id" placeholder={t('setup.products.form.vendorId')} {...field('vendorId')} />
        <input data-testid="product-form-image-url" placeholder={t('setup.products.form.imageUrl')} {...field('imageUrl')} />
        <button type="submit" disabled={busy} data-testid="product-form-submit">{editId ? t('setup.products.update') : t('setup.products.create')}</button>
        {editId && <button type="button" disabled={busy} onClick={() => { setEditId(null); setForm(EMPTY); }}>{t('setup.products.cancel')}</button>}
      </form>
      <table className="setup-table" data-testid="products-table">
        <thead><tr>
          <th>{t('setup.products.col.name')}</th>
          <th>{t('setup.products.col.category')}</th>
          <th>{t('setup.products.col.price')}</th>
          <th>{t('setup.products.col.stock')}</th>
          <th>{t('setup.products.col.actions')}</th>
        </tr></thead>
        <tbody>
          {products.map(p => (
            <Fragment key={p.id}>
              <tr data-testid={`product-row-${p.id}`}>
                <td>{p.name}</td><td>{p.category}</td><td data-testid={`product-price-${p.id}`}>{formatCurrency(p.price, p.currency)}</td><td>{p.stock}</td>
                <td>
                  <button disabled={busy} data-testid={`edit-product-${p.id}`} onClick={() => { setEditId(p.id); const {id,...rest}=p; setForm(rest); }}>{t('setup.products.edit')}</button>
                  <button
                    data-testid={`delete-product-${p.id}`}
                    disabled={busy}
                    aria-expanded={confirmingDelete === p.id}
                    aria-controls={`delete-product-${p.id}-panel`}
                    onClick={() => setConfirmingDelete(p.id)}
                  >{t('setup.products.delete')}</button>
                </td>
              </tr>
              {confirmingDelete === p.id && (
                <tr>
                  <td colSpan={5}>
                    <ConfirmPanel
                      id={`delete-product-${p.id}`}
                      message={t('setup.products.deleteConfirm', { name: p.name })}
                      confirmLabel={t('setup.products.deleteYes')}
                      keepLabel={t('setup.products.deleteKeep')}
                      busy={busy}
                      onConfirm={() => handleDelete(p.id)}
                      onKeep={() => setConfirmingDelete(null)}
                    />
                  </td>
                </tr>
              )}
            </Fragment>
          ))}
        </tbody>
      </table>
    </div>
  );
}
