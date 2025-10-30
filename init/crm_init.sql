CREATE SCHEMA IF NOT EXISTS public;

CREATE TABLE IF NOT EXISTS customers (
    id                BIGSERIAL PRIMARY KEY,
    external_user_id  VARCHAR(64) UNIQUE NOT NULL, 
    full_name         TEXT NOT NULL,
    email             TEXT,
    segment           TEXT,                         
    created_at        TIMESTAMPTZ DEFAULT now()
);

CREATE TABLE IF NOT EXISTS orders (
    id              BIGSERIAL PRIMARY KEY,
    customer_id     BIGINT REFERENCES customers(id),
    product_model   TEXT NOT NULL,                  
    price_rub       NUMERIC(12,2),
    status          TEXT DEFAULT 'paid',            
    ordered_at      TIMESTAMPTZ DEFAULT now()
);

CREATE TABLE IF NOT EXISTS prostheses (
    id               BIGSERIAL PRIMARY KEY,
    customer_id      BIGINT REFERENCES customers(id),
    serial_no        TEXT UNIQUE NOT NULL,
    model            TEXT NOT NULL,
    is_active        BOOLEAN DEFAULT true,
    activated_at     TIMESTAMPTZ DEFAULT now(),
    firmware_version TEXT
);

CREATE TABLE IF NOT EXISTS fittings (
    id               BIGSERIAL PRIMARY KEY,
    customer_id      BIGINT REFERENCES customers(id),
    prosthesis_id    BIGINT REFERENCES prostheses(id),
    fitted_at        TIMESTAMPTZ DEFAULT now()
);

CREATE TABLE IF NOT EXISTS ml_tuning_sessions (
    id               BIGSERIAL PRIMARY KEY,
    customer_id      BIGINT REFERENCES customers(id),
    prosthesis_id    BIGINT REFERENCES prostheses(id),
    tuned_at         TIMESTAMPTZ DEFAULT now(),
    notes            TEXT
);

INSERT INTO customers (external_user_id, full_name, email, segment)
VALUES
  ('prothetic1','Иван Петров','prothetic1@example.com','A'),
  ('resuwenishe140','Сергей Андреевич','resuwenishe140@yandex.ru','B'),
  ('prothetic3','Анна Сидорова','prothetic3@example.com','A')
ON CONFLICT (external_user_id) DO NOTHING;

INSERT INTO orders (customer_id, product_model, price_rub, status, ordered_at)
SELECT id, 'BP-Hand v2', 3500000, 'delivered', now() - interval '60 days' FROM customers WHERE external_user_id='prothetic1';
INSERT INTO orders (customer_id, product_model, price_rub, status, ordered_at)
SELECT id, 'BP-Hand v2', 3500000, 'fitting', now() - interval '35 days' FROM customers WHERE external_user_id='resuwenishe140';
INSERT INTO orders (customer_id, product_model, price_rub, status, ordered_at)
SELECT id, 'BP-Elbow v1', 4200000, 'delivered', now() - interval '80 days' FROM customers WHERE external_user_id='prothetic3';

INSERT INTO prostheses (customer_id, serial_no, model, is_active, activated_at, firmware_version)
SELECT id, 'BP2-001', 'BP-Hand v2', true, now() - interval '55 days', '2.3.1' FROM customers WHERE external_user_id='prothetic1';
INSERT INTO prostheses (customer_id, serial_no, model, is_active, activated_at, firmware_version)
SELECT id, 'BP2-045', 'BP-Hand v2', false, now() - interval '10 days', '2.4.0' FROM customers WHERE external_user_id='resuwenishe140';
INSERT INTO prostheses (customer_id, serial_no, model, is_active, activated_at, firmware_version)
SELECT id, 'BPE1-010', 'BP-Elbow v1', true, now() - interval '70 days', '1.9.5' FROM customers WHERE external_user_id='prothetic3';

INSERT INTO fittings (customer_id, prosthesis_id, fitted_at)
SELECT c.id, p.id, now() - interval '50 days'
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='prothetic1';
INSERT INTO fittings (customer_id, prosthesis_id, fitted_at)
SELECT c.id, p.id, now() - interval '5 days'
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='resuwenishe140';
INSERT INTO fittings (customer_id, prosthesis_id, fitted_at)
SELECT c.id, p.id, now() - interval '60 days'
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='prothetic3';

-- ML tuning sessions
INSERT INTO ml_tuning_sessions (customer_id, prosthesis_id, tuned_at, notes)
SELECT c.id, p.id, now() - interval '20 days', 'Initial calibration' 
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='prothetic1';
INSERT INTO ml_tuning_sessions (customer_id, prosthesis_id, tuned_at, notes)
SELECT c.id, p.id, now() - interval '7 days', 'Signal drift compensation' 
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='resuwenishe140';
INSERT INTO ml_tuning_sessions (customer_id, prosthesis_id, tuned_at, notes)
SELECT c.id, p.id, now() - interval '40 days', 'Firmware update retune' 
FROM customers c JOIN prostheses p ON p.customer_id=c.id WHERE c.external_user_id='prothetic3';
